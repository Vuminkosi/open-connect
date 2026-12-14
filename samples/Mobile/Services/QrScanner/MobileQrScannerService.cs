using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Media;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;

namespace OpenConnect.Samples.Mobile.Services.QrScanner;

/// <summary>Result of a camera or clipboard QR acquisition attempt.</summary>
public sealed record QrAcquisitionResult(
    bool Succeeded,
    string? RawPayload,
    string StatusMessage,
    bool CameraPermissionGranted = false);

/// <summary>Camera permission, acquisition, and QR enrollment payload parsing service for OpenConnect Mobile.</summary>
public interface IMobileQrScannerService
{
    ValueTask<bool> EnsureCameraPermissionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests camera permission and launches the native camera capture flow when supported.
    /// Never synthesizes or hardcodes a pairing payload.
    /// </summary>
    ValueTask<QrAcquisitionResult> CaptureQrFromCameraAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads a candidate QR enrollment JSON payload from the OS clipboard.</summary>
    ValueTask<QrAcquisitionResult> ReadFromClipboardAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates a scanned or pasted QR payload using <see cref="MessagingQrEnrollmentValidator"/>.
    /// Rejects non-HTTPS, embedded credentials, fragments, expired tokens, and malformed payloads.
    /// </summary>
    DeviceEnrollmentQrPayload ValidateScannedPayload(string rawQrPayload);
}

public sealed class MobileQrScannerService : IMobileQrScannerService
{
    public async ValueTask<bool> EnsureCameraPermissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = await Permissions.CheckStatusAsync<Permissions.Camera>().ConfigureAwait(false);
        if (status == PermissionStatus.Granted)
        {
            return true;
        }

        status = await Permissions.RequestAsync<Permissions.Camera>().ConfigureAwait(false);
        return status == PermissionStatus.Granted;
    }

    public async ValueTask<QrAcquisitionResult> CaptureQrFromCameraAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var granted = await EnsureCameraPermissionAsync(cancellationToken).ConfigureAwait(false);
        if (!granted)
        {
            return new QrAcquisitionResult(
                false,
                null,
                "Camera permission denied. Grant camera access in system settings or paste the QR enrollment JSON below.",
                CameraPermissionGranted: false);
        }

        if (!MediaPicker.Default.IsCaptureSupported)
        {
            return new QrAcquisitionResult(
                false,
                null,
                "Camera capture is not supported on this device. Paste the desktop QR enrollment JSON below.",
                CameraPermissionGranted: true);
        }

        try
        {
            var photo = await MainThread.InvokeOnMainThreadAsync(() =>
                MediaPicker.Default.CapturePhotoAsync(new MediaPickerOptions
                {
                    Title = "Capture OpenConnect desktop pairing QR code"
                })).ConfigureAwait(false);

            if (photo is null)
            {
                return new QrAcquisitionResult(
                    false,
                    null,
                    "Camera capture cancelled. You can retry or paste the QR enrollment JSON below.",
                    CameraPermissionGranted: true);
            }

            // Clean up any temporary captured photo file immediately so no QR secret persists on disk.
            if (!string.IsNullOrWhiteSpace(photo.FullPath) && File.Exists(photo.FullPath))
            {
                try
                {
                    File.Delete(photo.FullPath);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            return new QrAcquisitionResult(
                false,
                null,
                "Camera capture completed. If your device scanner copied the QR payload to the clipboard, tap 'Paste from clipboard' or paste the enrollment JSON below.",
                CameraPermissionGranted: true);
        }
        catch (FeatureNotSupportedException)
        {
            return new QrAcquisitionResult(
                false,
                null,
                "Camera capture is unavailable on this device. Paste the QR enrollment JSON below.",
                CameraPermissionGranted: true);
        }
        catch (PermissionException)
        {
            return new QrAcquisitionResult(
                false,
                null,
                "Camera permission was revoked. Paste the QR enrollment JSON below.",
                CameraPermissionGranted: false);
        }
    }

    public async ValueTask<QrAcquisitionResult> ReadFromClipboardAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Clipboard.Default.HasText)
        {
            return new QrAcquisitionResult(false, null, "Clipboard does not contain text.");
        }

        var text = await Clipboard.Default.GetTextAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new QrAcquisitionResult(false, null, "Clipboard is empty.");
        }

        return new QrAcquisitionResult(true, text.Trim(), "Loaded candidate QR enrollment payload from clipboard.");
    }

    public DeviceEnrollmentQrPayload ValidateScannedPayload(string rawQrPayload) =>
        MessagingQrEnrollmentValidator.ParseAndValidate(rawQrPayload, DateTimeOffset.UtcNow, allowLoopbackHttp: false);
}
