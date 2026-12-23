#if IOS || MACCATALYST
using AVFoundation;
using CoreAnimation;
using CoreFoundation;
using CoreVideo;
using Foundation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using UIKit;
using MSize = Microsoft.Maui.Graphics.Size;

namespace ZXing.Net.Maui
{
	internal partial class CameraManager
	{
		/// <summary>
		/// Gets a value indicating whether barcode scanning is supported on this device.
		/// </summary>
		public static partial bool IsSupported
		{
			get
			{
				try
				{
					var discoverySession = AVCaptureDeviceDiscoverySession.Create(
						CaptureDevices(),
						AVMediaTypes.Video,
						AVCaptureDevicePosition.Unspecified);
					return (discoverySession?.Devices?.Length ?? 0) > 0;
				}
				catch
				{
					return false;
				}
			}
		}

		// Serialize teardown and startup even when MAUI replaces the handler and its manager.
		static readonly DispatchQueue sessionQueue = new("ZXing.CameraSession");

		readonly AVCaptureSession captureSession = new()
		{
			SessionPreset = AVCaptureSession.Preset640x480
		};
		AVCaptureDevice captureDevice;
		AVCaptureInput captureInput = null;
		PreviewView view;
		AVCaptureVideoDataOutput videoDataOutput;
		CaptureDelegate captureDelegate;
		DispatchQueue dispatchQueue;
		CameraConfiguration? appliedConfiguration;
		bool isConnected;
		int connectionGeneration;
		Dictionary<NSString, MSize> Resolutions => new()
		{
			{ AVCaptureSession.Preset352x288, new MSize(352, 288) },
			{ AVCaptureSession.PresetMedium, new MSize(480, 360) },
			{ AVCaptureSession.Preset640x480, new MSize(640, 480) },
			{ AVCaptureSession.Preset1280x720, new MSize(1280, 720) },
			{ AVCaptureSession.Preset1920x1080, new MSize(1920, 1080) },
			{ AVCaptureSession.Preset3840x2160, new MSize(3840, 2160) },
		};

		public NativePlatformCameraPreviewView CreateNativeView()
		{
			var videoPreviewLayer = new AVCaptureVideoPreviewLayer(captureSession)
			{
				VideoGravity = AVLayerVideoGravity.ResizeAspectFill
			};

			view = new PreviewView(videoPreviewLayer);

			return view;
		}

		public void Connect()
		{
			view?.StartObservingOrientationChanges();
			var configuration = Configuration;
			var zoomFactor = ZoomFactor;
			var generation = Volatile.Read(ref connectionGeneration);
			sessionQueue.DispatchAsync(() => ConnectSession(configuration, zoomFactor, generation));
		}

		void ConnectSession(CameraConfiguration configuration, float zoomFactor, int generation)
		{
			if (isConnected || generation != Volatile.Read(ref connectionGeneration))
				return;

			isConnected = true;

			if (videoDataOutput == null)
			{
				videoDataOutput = new AVCaptureVideoDataOutput();

				var videoSettings = NSDictionary.FromObjectAndKey(
					new NSNumber((int)CVPixelFormatType.CV32BGRA),
					CVPixelBuffer.PixelFormatTypeKey);

				videoDataOutput.WeakVideoSettings = videoSettings;

				if (captureDelegate == null)
				{
					captureDelegate = new CaptureDelegate
					(
						cvPixelBuffer =>
							FrameReady?.Invoke(this, new CameraFrameBufferEventArgs(new Readers.PixelBufferHolder
							{
								Data = cvPixelBuffer,
								Size = new MSize(cvPixelBuffer.Width, cvPixelBuffer.Height)
							}))
					);
				}

				if (dispatchQueue == null)
					dispatchQueue = new DispatchQueue("CameraBufferQueue");

				videoDataOutput.AlwaysDiscardsLateVideoFrames = true;
				videoDataOutput.SetSampleBufferDelegate(captureDelegate, dispatchQueue);
			}

			UpdateCamera(configuration, zoomFactor, generation, startIfStopped: true);
		}

		public void UpdateCamera()
		{
			var configuration = Configuration;
			var zoomFactor = ZoomFactor;
			var generation = Volatile.Read(ref connectionGeneration);
			sessionQueue.DispatchAsync(() => UpdateCamera(configuration, zoomFactor, generation, startIfStopped: false));
		}

		void UpdateCamera(CameraConfiguration configuration, float zoomFactor, int generation, bool startIfStopped)
		{
			if (!isConnected || generation != Volatile.Read(ref connectionGeneration))
				return;

			var hasInput = ContainsReference(captureSession.Inputs, captureInput);
			var hasOutput = ContainsReference(captureSession.Outputs, videoDataOutput);
			if (RequiresCameraConfiguration(appliedConfiguration, configuration, hasInput, hasOutput))
			{
				var device = SelectCaptureDevice(configuration);
				if (device is null)
				{
					Console.WriteLine("No camera capture device is available.");
					return;
				}

				var preset = SelectResolutionPreset(device, configuration.CameraResolutionSelector);
				if (generation != Volatile.Read(ref connectionGeneration))
					return;

				var input = AVCaptureDeviceInput.FromDevice(device);
				if (input == null)
				{
					Console.WriteLine("Could not create camera input.");
					return;
				}

				captureSession.BeginConfiguration();
				try
				{
					if (!hasOutput)
					{
						if (!captureSession.CanAddOutput(videoDataOutput))
						{
							input.Dispose();
							Console.WriteLine("Could not add video output to the camera session.");
							return;
						}

						captureSession.AddOutput(videoDataOutput);
					}

					if (hasInput)
						captureSession.RemoveInput(captureInput);

					if (!captureSession.CanAddInput(input))
					{
						if (hasInput && captureSession.CanAddInput(captureInput))
							captureSession.AddInput(captureInput);

						input.Dispose();
						Console.WriteLine("Could not add camera input to the camera session.");
						return;
					}

					captureSession.AddInput(input);
					captureInput?.Dispose();
					captureInput = input;

					if (!ReferenceEquals(captureDevice, device))
						captureDevice?.Dispose();
					captureDevice = device;

					if (preset != null && captureSession.CanSetSessionPreset(preset))
						captureSession.SessionPreset = preset;
					appliedConfiguration = configuration;

#if IOS
					// Enable multitasking camera access for iPadOS Windowed Apps mode
					// MultitaskingCameraAccess API is available on iPadOS 16+.
					if (OperatingSystem.IsIOSVersionAtLeast(16) && !OperatingSystem.IsMacCatalyst())
					{
#pragma warning disable CA1416
						EnableMultitaskingCameraAccess();
#pragma warning restore CA1416
					}
#endif
				}
				finally
				{
					captureSession.CommitConfiguration();
				}
			}

			if (startIfStopped && generation == Volatile.Read(ref connectionGeneration) && !captureSession.Running)
				captureSession.StartRunning();

			ApplyZoomFactor(zoomFactor);
		}

		static AVCaptureDevice SelectCaptureDevice(CameraConfiguration configuration)
		{
			using var discoverySession = AVCaptureDeviceDiscoverySession.Create(CaptureDevices(), AVMediaTypes.Video, AVCaptureDevicePosition.Unspecified);

			if (configuration.SelectedCameraDeviceId != null)
				return discoverySession.Devices.FirstOrDefault(device => device.UniqueID == configuration.SelectedCameraDeviceId)
					?? AVCaptureDevice.GetDefaultDevice(AVMediaTypes.Video);

			AVCaptureDevice wideAngleDevice = null;
			AVCaptureDevice fallbackDevice = null;
			var position = configuration.CameraLocation == CameraLocation.Front
				? AVCaptureDevicePosition.Front
				: AVCaptureDevicePosition.Back;

			foreach (var device in discoverySession.Devices)
			{
				if (device.Position != position ||
					device.DeviceType == AVCaptureDeviceType.BuiltInTrueDepthCamera ||
					device.DeviceType == AVCaptureDeviceType.BuiltInLiDarDepthCamera)
					continue;

				if (device.DeviceType == AVCaptureDeviceType.BuiltInDualCamera ||
					device.DeviceType == AVCaptureDeviceType.BuiltInTripleCamera ||
					device.DeviceType == AVCaptureDeviceType.BuiltInDualWideCamera)
					return device;

				if (device.DeviceType == AVCaptureDeviceType.BuiltInWideAngleCamera)
					wideAngleDevice ??= device;
				else
					fallbackDevice ??= device;
			}

			return wideAngleDevice ?? fallbackDevice ?? AVCaptureDevice.GetDefaultDevice(AVMediaTypes.Video);
		}

		partial void ApplyCameraOptions() => UpdateCamera();

		private static partial bool ShouldApplyPlatformCameraOptions(CameraManagerOptions currentOptions, CameraManagerOptions nextOptions)
			=> false;

#if IOS
		[SupportedOSPlatform("ios16.0")]
		[UnsupportedOSPlatform("maccatalyst")]
		void EnableMultitaskingCameraAccess()
		{
			if (captureSession.MultitaskingCameraAccessSupported)
			{
				captureSession.MultitaskingCameraAccessEnabled = true;
			}
		}
#endif

		NSString SelectResolutionPreset(AVCaptureDevice device, CameraResolutionSelectorDelegate selector)
		{
			var supportedPresets = Resolutions
				.Where(resolution => device.SupportsAVCaptureSessionPreset(resolution.Key))
				.ToList();

			if (supportedPresets.Count == 0)
				return null;

			var selectedResolution = SelectResolution(selector, supportedPresets.Select(resolution => new CameraResolution((int)resolution.Value.Width, (int)resolution.Value.Height)).ToList());
			return supportedPresets
				.OrderBy(resolution => Distance(resolution.Value, selectedResolution))
				.First()
				.Key;
		}

		static CameraResolution SelectResolution(CameraResolutionSelectorDelegate selector, IReadOnlyList<CameraResolution> availableResolutions)
		{
			var resolution = new CameraResolution(640, 480);
			if (selector != null)
			{
				// Preserve the callback's UI-thread context without holding a session configuration open.
				DispatchQueue.MainQueue.DispatchSync(() =>
				{
					try
					{
						resolution = selector(availableResolutions) ?? resolution;
					}
					catch (Exception ex)
					{
						System.Diagnostics.Debug.WriteLine($"Camera resolution selector failed: {ex.Message}");
					}
				});
			}

			return resolution;
		}

		static double Distance(MSize availableResolution, CameraResolution selectedResolution)
		{
			var widthDifference = availableResolution.Width - selectedResolution.Width;
			var heightDifference = availableResolution.Height - selectedResolution.Height;
			return (widthDifference * widthDifference) + (heightDifference * heightDifference);
		}

		public Task<IReadOnlyList<CameraInfo>> GetAvailableCameras()
		{
			var cameras = new List<CameraInfo>();

			var discoverySession = AVCaptureDeviceDiscoverySession.Create(CaptureDevices(), AVMediaTypes.Video, AVCaptureDevicePosition.Unspecified);
			foreach (var device in discoverySession.Devices)
			{
				var location = device.Position == AVCaptureDevicePosition.Front 
					? CameraLocation.Front 
					: CameraLocation.Rear;
				
				var name = device.LocalizedName ?? $"Camera ({(location == CameraLocation.Front ? "Front" : "Rear")})";
				
				cameras.Add(new CameraInfo(device.UniqueID, name, location));
			}

			return Task.FromResult<IReadOnlyList<CameraInfo>>(cameras);
		}


		public void Disconnect()
		{
			// Invalidate queued setup immediately; the session queue still owns native teardown.
			Interlocked.Increment(ref connectionGeneration);
			view?.StopObservingOrientationChanges();
			sessionQueue.DispatchAsync(DisconnectSession);
		}

		void DisconnectSession()
		{
			if (!isConnected)
				return;

			isConnected = false;

			if (captureSession.Running)
				captureSession.StopRunning();

			if (ContainsReference(captureSession.Outputs, videoDataOutput))
				captureSession.RemoveOutput(videoDataOutput);

			if (captureInput != null)
			{
				if (captureSession.Inputs.Contains(captureInput))
					captureSession.RemoveInput(captureInput);

				captureInput.Dispose();
				captureInput = null;
			}

			captureDevice?.Dispose();
			captureDevice = null;
			appliedConfiguration = null;
		}

		public void UpdateTorch(bool on) => sessionQueue.DispatchAsync(() => ApplyTorch(on));

		void ApplyTorch(bool on)
		{
			if (captureDevice != null && captureDevice.HasTorch && captureDevice.TorchAvailable)
			{
				var isOn = captureDevice?.TorchActive ?? false;

				try
				{
					if (on != isOn)
					{
						CaptureDevicePerformWithLockedConfiguration(() =>
							captureDevice.TorchMode = on ? AVCaptureTorchMode.On : AVCaptureTorchMode.Off);
					}
				}
				catch (Exception ex)
				{
					Console.WriteLine(ex);
				}
			}
		}

		partial void ApplyZoomFactor()
		{
			var zoomFactor = ZoomFactor;
			sessionQueue.DispatchAsync(() => ApplyZoomFactor(zoomFactor));
		}

		void ApplyZoomFactor(float zoomFactor)
		{
			if (captureDevice == null)
				return;

			var minZoomFactor = 1f;
			// Cap zoom to the max optical range (higher values can engage digital zoom and degrade clarity).
			var maxZoomFactor = Math.Min((float)captureDevice.ActiveFormat.VideoMaxZoomFactor, 5.0f);
			if (maxZoomFactor < minZoomFactor)
				maxZoomFactor = minZoomFactor;

			var normalizedZoomFactor = zoomFactor * (maxZoomFactor - minZoomFactor) + minZoomFactor;
			if (normalizedZoomFactor < minZoomFactor)
				normalizedZoomFactor = minZoomFactor;
			else if (normalizedZoomFactor > maxZoomFactor)
				normalizedZoomFactor = maxZoomFactor;

			CaptureDevicePerformWithLockedConfiguration(() =>
				captureDevice.VideoZoomFactor = normalizedZoomFactor);
		}

		public void Focus(Microsoft.Maui.Graphics.Point point)
			=> sessionQueue.DispatchAsync(() => ApplyFocus(point));

		void ApplyFocus(Microsoft.Maui.Graphics.Point point)
		{
			if (captureDevice == null)
				return;

			var focusMode = AVCaptureFocusMode.AutoFocus;
			if (captureDevice.IsFocusModeSupported(AVCaptureFocusMode.ContinuousAutoFocus))
				focusMode = AVCaptureFocusMode.ContinuousAutoFocus;

			//See if it supports focusing on a point
			if (captureDevice.FocusPointOfInterestSupported && !captureDevice.AdjustingFocus)
			{
				CaptureDevicePerformWithLockedConfiguration(() =>
				{
					//Focus at the point touched
					captureDevice.FocusPointOfInterest = point;
					captureDevice.FocusMode = focusMode;
				});
			}
		}

		void CaptureDevicePerformWithLockedConfiguration(Action handler)
		{
			if (captureDevice.LockForConfiguration(out var err))
			{
				try
				{
					handler();
				}
				finally
				{
					captureDevice.UnlockForConfiguration();
				}
			}
		}

		public void AutoFocus() => sessionQueue.DispatchAsync(ApplyAutoFocus);

		void ApplyAutoFocus()
		{
			if (captureDevice == null)
				return;

			var focusMode = AVCaptureFocusMode.AutoFocus;
			if (captureDevice.IsFocusModeSupported(AVCaptureFocusMode.ContinuousAutoFocus))
				focusMode = AVCaptureFocusMode.ContinuousAutoFocus;

			CaptureDevicePerformWithLockedConfiguration(() =>
			{
				if (captureDevice.FocusPointOfInterestSupported)
					captureDevice.FocusPointOfInterest = CoreGraphics.CGPoint.Empty;
				captureDevice.FocusMode = focusMode;
			});
		}

		public void Dispose() => Disconnect();

		static AVCaptureDeviceType[] CaptureDevices()
		{
			AVCaptureDeviceType[] deviceTypes =
			[
				AVCaptureDeviceType.BuiltInWideAngleCamera,
				AVCaptureDeviceType.BuiltInTelephotoCamera,
				AVCaptureDeviceType.BuiltInDualCamera
			];

			if (OperatingSystem.IsIOSVersionAtLeast(11, 1) || OperatingSystem.IsMacCatalystVersionAtLeast(11, 1))
			{
				deviceTypes = [.. deviceTypes,
				AVCaptureDeviceType.BuiltInTrueDepthCamera];
			}

			if (OperatingSystem.IsIOSVersionAtLeast(13) || OperatingSystem.IsMacCatalystVersionAtLeast(13))
			{
				deviceTypes = [.. deviceTypes,
				AVCaptureDeviceType.BuiltInUltraWideCamera,
				AVCaptureDeviceType.BuiltInTripleCamera,
				AVCaptureDeviceType.BuiltInDualWideCamera];
			}

			if (OperatingSystem.IsIOSVersionAtLeast(15, 4) || OperatingSystem.IsMacCatalystVersionAtLeast(15, 4))
			{
				deviceTypes = [.. deviceTypes,
				AVCaptureDeviceType.BuiltInLiDarDepthCamera];
			}

			return deviceTypes;
		}
	}

	class PreviewView : UIView
	{
		public PreviewView(AVCaptureVideoPreviewLayer layer) : base()
		{
			PreviewLayer = layer;

			PreviewLayer.Frame = Layer.Bounds;
			Layer.AddSublayer(PreviewLayer);
		}

		public readonly AVCaptureVideoPreviewLayer PreviewLayer;
		NSObject orientationObserver;
		UIInterfaceOrientation? lastInterfaceOrientation;

		public void StartObservingOrientationChanges()
		{
			if (orientationObserver != null)
				return;

			UIDevice.CurrentDevice.BeginGeneratingDeviceOrientationNotifications();
			orientationObserver = NSNotificationCenter.DefaultCenter.AddObserver(
				UIDevice.OrientationDidChangeNotification,
				_ => RequestLayoutUpdate());

			RequestLayoutUpdate();
		}

		public void StopObservingOrientationChanges()
		{
			if (orientationObserver == null)
				return;

			NSNotificationCenter.DefaultCenter.RemoveObserver(orientationObserver);
			orientationObserver.Dispose();
			orientationObserver = null;
			UIDevice.CurrentDevice.EndGeneratingDeviceOrientationNotifications();
		}

		public override void LayoutSubviews()
		{
			base.LayoutSubviews();
			var interfaceOrientation = GetInterfaceOrientation();
			var transform = CATransform3D.MakeRotation(0, 0, 0, 1.0f);
			switch (interfaceOrientation)
			{
				case UIInterfaceOrientation.Portrait:
					transform = CATransform3D.MakeRotation(0, 0, 0, 1.0f);
					break;
				case UIInterfaceOrientation.PortraitUpsideDown:
					transform = CATransform3D.MakeRotation((nfloat)Math.PI, 0, 0, 1.0f);
					break;
				case UIInterfaceOrientation.LandscapeLeft:
					transform = CATransform3D.MakeRotation((nfloat)(Math.PI / 2), 0, 0, 1.0f);
					break;
				case UIInterfaceOrientation.LandscapeRight:
					transform = CATransform3D.MakeRotation((nfloat)(-Math.PI / 2), 0, 0, 1.0f);
					break;
			}

			PreviewLayer.Transform = transform;
			PreviewLayer.Frame = Layer.Bounds;
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
				StopObservingOrientationChanges();

			base.Dispose(disposing);
		}

		void RequestLayoutUpdate()
		{
			if (NSThread.IsMain)
			{
				UpdateLayout();
				return;
			}

			BeginInvokeOnMainThread(UpdateLayout);
		}

		void UpdateLayout()
		{
			SetNeedsLayout();
			if (Window != null)
				LayoutIfNeeded();
		}

		UIInterfaceOrientation GetInterfaceOrientation()
		{
			var interfaceOrientation = GetSceneInterfaceOrientation()
				?? GetDeviceInterfaceOrientation()
				?? lastInterfaceOrientation
				?? UIInterfaceOrientation.Portrait;

			lastInterfaceOrientation = interfaceOrientation;
			return interfaceOrientation;
		}

		UIInterfaceOrientation? GetSceneInterfaceOrientation()
		{
			if (!SupportsWindowScenes())
				return null;

#pragma warning disable CA1416
			var currentWindowScene = Window?.WindowScene;
			if (currentWindowScene != null)
			{
				var currentOrientation = GetWindowSceneInterfaceOrientation(currentWindowScene);
				if (IsKnownOrientation(currentOrientation))
					return currentOrientation;
			}

			foreach (var scene in GetConnectedWindowScenes())
			{
				var sceneOrientation = GetWindowSceneInterfaceOrientation(scene);
				if (IsForegroundScene(scene) && HasKeyWindow(scene) && IsKnownOrientation(sceneOrientation))
					return sceneOrientation;
			}

			foreach (var scene in GetConnectedWindowScenes())
			{
				var sceneOrientation = GetWindowSceneInterfaceOrientation(scene);
				if (IsForegroundScene(scene) && IsKnownOrientation(sceneOrientation))
					return sceneOrientation;
			}
#pragma warning restore CA1416

			return null;
		}

		static IEnumerable<UIWindowScene> GetConnectedWindowScenes()
		{
			var application = UIApplication.SharedApplication;
			if (application?.ConnectedScenes == null)
				yield break;

			foreach (var scene in application.ConnectedScenes)
			{
				if (scene is UIWindowScene windowScene)
					yield return windowScene;
			}
		}

		static UIInterfaceOrientation? GetDeviceInterfaceOrientation()
		{
			switch (UIDevice.CurrentDevice.Orientation)
			{
				case UIDeviceOrientation.Portrait:
					return UIInterfaceOrientation.Portrait;
				case UIDeviceOrientation.PortraitUpsideDown:
					return UIInterfaceOrientation.PortraitUpsideDown;
				case UIDeviceOrientation.LandscapeLeft:
					return UIInterfaceOrientation.LandscapeRight;
				case UIDeviceOrientation.LandscapeRight:
					return UIInterfaceOrientation.LandscapeLeft;
				default:
					return null;
			}
		}

		static UIInterfaceOrientation GetWindowSceneInterfaceOrientation(UIWindowScene scene)
		{
#if IOS
			if (OperatingSystem.IsIOSVersionAtLeast(26))
				return scene.EffectiveGeometry.InterfaceOrientation;
#elif MACCATALYST
			if (OperatingSystem.IsMacCatalystVersionAtLeast(26))
				return scene.EffectiveGeometry.InterfaceOrientation;
#endif

#pragma warning disable CA1422
			return scene.InterfaceOrientation;
#pragma warning restore CA1422
		}

		static bool HasKeyWindow(UIWindowScene scene)
		{
			foreach (var window in scene.Windows)
			{
				if (window.IsKeyWindow)
					return true;
			}

			return false;
		}

		static bool IsForegroundScene(UIWindowScene scene)
			=> scene.ActivationState == UISceneActivationState.ForegroundActive
				|| scene.ActivationState == UISceneActivationState.ForegroundInactive;

		static bool IsKnownOrientation(UIInterfaceOrientation orientation)
			=> orientation != UIInterfaceOrientation.Unknown;

		static bool SupportsWindowScenes()
		{
#if IOS
			return OperatingSystem.IsIOSVersionAtLeast(13);
#elif MACCATALYST
			return OperatingSystem.IsMacCatalystVersionAtLeast(13);
#else
			return false;
#endif
		}
	}
}
#endif
