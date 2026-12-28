using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace PulsarBattery.ViewModels;

/// <summary>Artwork of the connected mouse: the packaged image first, the official one once it is cached.</summary>
public sealed partial class MainViewModel
{
    private ImageSource? _deviceImage;
    private CancellationTokenSource? _deviceImageLoadCancellation;
    private string? _deviceImageModel;
    private int? _deviceImageProtocolModelId;
    private bool _hasDeviceImageIdentity;
    private bool _deviceImageLoadInProgress;
    private int _deviceImageFailures;
    private long _deviceImageRetryAt;

    public ImageSource? DeviceImage => _deviceImage;

    private void BeginDeviceImageUpdate(string model, int? protocolModelId = null)
    {
        var sameIdentity = _hasDeviceImageIdentity
            && string.Equals(_deviceImageModel, model, StringComparison.Ordinal)
            && _deviceImageProtocolModelId == protocolModelId;
        if (sameIdentity)
        {
            if (_deviceImageLoadInProgress || _deviceImageFailures == 0
                || !_isWindowActive || Environment.TickCount64 < _deviceImageRetryAt)
            {
                return;
            }

            StartOfficialDeviceImageLoad(model, protocolModelId);
            return;
        }

        var isNewModel = !string.Equals(_deviceImageModel, model, StringComparison.Ordinal);
        _deviceImageLoadCancellation?.Cancel();
        _deviceImageLoadCancellation = null;
        _deviceImageModel = model;
        _deviceImageProtocolModelId = protocolModelId;
        _hasDeviceImageIdentity = true;
        _deviceImageLoadInProgress = false;
        _deviceImageFailures = 0;

        if (isNewModel)
        {
            SetDeviceImage(DeviceImageService.GetPackagedImage(model));
        }

        // Several editions share each of these names, so only the model id tells which official picture is right.
        if (protocolModelId is not null || model is not ("X2 CrazyLight" or "X2 CrazyLight Medium Blue Archive Edition"))
        {
            StartOfficialDeviceImageLoad(model, protocolModelId);
        }
    }

    private void StartOfficialDeviceImageLoad(string model, int? protocolModelId)
    {
        if (DeviceImageService.GetOfficialImage(model, protocolModelId) is null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _deviceImageLoadCancellation = cancellation;
        _deviceImageLoadInProgress = true;
        _ = LoadOfficialDeviceImageAsync(model, protocolModelId, cancellation);
    }

    private async Task LoadOfficialDeviceImageAsync(
        string model,
        int? protocolModelId,
        CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        try
        {
            var imageUri = await DeviceImageService.GetCachedOfficialImageAsync(model, protocolModelId, cancellationToken);
            if (cancellationToken.IsCancellationRequested
                || !_hasDeviceImageIdentity
                || !string.Equals(_deviceImageModel, model, StringComparison.Ordinal)
                || _deviceImageProtocolModelId != protocolModelId)
            {
                return;
            }

            if (imageUri is null)
            {
                DeferDeviceImageRetry();
                return;
            }

            _deviceImageFailures = 0;
            SetDeviceImage(imageUri);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (ReferenceEquals(_deviceImageLoadCancellation, cancellation))
            {
                DeferDeviceImageRetry();
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(MainViewModel), ex);
            if (!cancellationToken.IsCancellationRequested
                && string.Equals(_deviceImageModel, model, StringComparison.Ordinal)
                && _deviceImageProtocolModelId == protocolModelId)
            {
                DeferDeviceImageRetry();
            }
        }
        finally
        {
            if (ReferenceEquals(_deviceImageLoadCancellation, cancellation))
            {
                _deviceImageLoadCancellation = null;
                _deviceImageLoadInProgress = false;
            }

            cancellation.Dispose();
        }
    }

    private void DeferDeviceImageRetry()
    {
        _deviceImageFailures++;
        _deviceImageRetryAt = Environment.TickCount64 + (long)DeviceImageService.RetryDelay(_deviceImageFailures).TotalMilliseconds;
    }

    private void SetDeviceImage(Uri? imageUri)
    {
        if (imageUri is null)
        {
            _deviceImage = null;
        }
        else
        {
            var bitmap = new BitmapImage();
            bitmap.ImageFailed += (_, _) =>
            {
                if (!ReferenceEquals(_deviceImage, bitmap))
                {
                    return;
                }

                DeferDeviceImageRetry();
                var fallback = DeviceImageService.GetPackagedImage(_deviceImageModel ?? ModelName);
                SetDeviceImage(fallback != imageUri ? fallback : null);
            };
            _deviceImage = bitmap;
            bitmap.UriSource = imageUri;
        }

        OnPropertyChanged(nameof(DeviceImage));
    }
}
