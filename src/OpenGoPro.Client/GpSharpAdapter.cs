using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using GpSharp.Core;
using GpSharp.Data;
using GpSharp.GoPro;
using GpSharp.Network;

namespace OpenGoPro.Client;

public sealed class GpSharpAdapter : IGpSharpAdapter
{
    private static readonly TimeSpan DiscoveryWindow = TimeSpan.FromSeconds(5);
    private readonly OgpSdk _sdk;
    private readonly ConcurrentDictionary<string, DiscoveredDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, GoPro> _cameras = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    public GpSharpAdapter(OgpSdk sdk)
    {
        _sdk = sdk;
    }

    public async Task<IReadOnlyList<CameraSummary>> ListCamerasAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DiscoveryWindow);
        var discovered = new Dictionary<string, DiscoveredDevice>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await foreach (var device in _sdk.DiscoverAsync(timeout.Token).WithCancellation(timeout.Token))
            {
                var id = device.Id.PartialSerial;
                discovered.TryAdd(id, device);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }

        foreach (var (id, device) in discovered)
        {
            _devices[id] = device;
        }

        return discovered.Values
            .Select(device => new CameraSummary(
                device.Id.PartialSerial,
                device.Name,
                device.Model,
                device.IpAddress,
                device.Port,
                device.ConnectionType.ToString(),
                device.DiscoveryInterface?.LocalLink.ToString()))
            .ToArray();
    }

    public async Task<MediaList> GetMediaListAsync(string cameraId)
    {
        var camera = await GetCameraAsync(cameraId);
        var result = await camera.Commands.GetMediaListAsync();
        if (!result.IsSuccess)
        {
            throw result.Error ?? new InvalidOperationException("GPSharp failed to retrieve the media list.");
        }

        return result.Value
            ?? throw new InvalidOperationException("GPSharp returned a successful media result without a value.");
    }

    public async Task SetShutterAsync(string cameraId, bool on)
    {
        var camera = await GetCameraAsync(cameraId);
        var result = await camera.Commands.SetShutterAsync(on);
        if (!result.IsSuccess)
        {
            throw result.Error ?? new InvalidOperationException("GPSharp failed to change shutter state.");
        }
    }

    public async Task<CameraState> GetCameraStateAsync(string cameraId, CancellationToken cancellationToken = default)
    {
        var camera = await GetCameraAsync(cameraId, cancellationToken);
        return RequireValue(await camera.Statuses.GetCameraStateAsync(cancellationToken), "camera state");
    }

    public async Task<JsonElement> GetSettingAsync(string cameraId, int settingId, CancellationToken cancellationToken = default)
    {
        ValidateId(settingId, nameof(settingId));
        var camera = await GetCameraAsync(cameraId, cancellationToken);
        if (OpenGoProProtocolCatalog.GetSetting(settingId)?.ClrType?.IsEnum == true)
        {
            var result = await camera.Settings.GetEnumSetting(settingId).GetValueAsync(cancellationToken);
            if (!result.IsSuccess && result.Error is JsonException)
                throw new SettingOptionException($"Setting {settingId} returned an unknown or invalid enum option.");
            var value = RequireValue(result, "setting");
            return JsonSerializer.SerializeToElement(value.ToString());
        }
        return RequireValue(await camera.Settings.GetSetting(settingId).GetValueAsync<JsonElement>(cancellationToken), "setting");
    }

    public async Task<JsonElement> GetStatusAsync(string cameraId, int statusId, CancellationToken cancellationToken = default)
    {
        ValidateId(statusId, nameof(statusId));
        var camera = await GetCameraAsync(cameraId, cancellationToken);
        return RequireValue(await camera.Statuses.GetStatus(statusId).GetValueAsync<JsonElement>(cancellationToken), "status");
    }

    public async Task SetSettingAsync(string cameraId, int settingId, JsonElement option, CancellationToken cancellationToken = default)
    {
        ValidateId(settingId, nameof(settingId));
        var value = SettingOptions.Resolve(settingId, option);
        var camera = await GetCameraAsync(cameraId, cancellationToken);
        var result = value is Enum enumValue
            ? await camera.Settings.GetEnumSetting(settingId).SetValueAsync(enumValue, cancellationToken)
            : await camera.Settings.GetSetting(settingId).SetValueAsync((long)value, cancellationToken);
        if (!result.IsSuccess)
        {
            throw result.Error ?? new InvalidOperationException("GPSharp failed to update the setting.");
        }
    }

    private static T RequireValue<T>(Result<T> result, string operation)
    {
        if (!result.IsSuccess)
        {
            throw result.Error ?? new InvalidOperationException($"GPSharp failed to read {operation}.");
        }
        return result.Value ?? throw new InvalidOperationException($"GPSharp returned no {operation} value.");
    }

    private static void ValidateId(int id, string name)
    {
        if (id < 0)
        {
            throw new ArgumentOutOfRangeException(name, "IDs must be non-negative.");
        }
    }

    private async Task<GoPro> GetCameraAsync(string cameraId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_cameras.TryGetValue(cameraId, out var camera))
        {
            return camera;
        }

        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            if (_cameras.TryGetValue(cameraId, out camera))
            {
                return camera;
            }

            if (!_devices.TryGetValue(cameraId, out var device))
            {
                throw new InvalidOperationException(
                    $"Camera '{cameraId}' is not in the current discovery list. Run list_cameras first.");
            }

            camera = await _sdk.ConnectAsync(device);
            return _cameras.GetOrAdd(cameraId, camera);
        }
        finally
        {
            _connectLock.Release();
        }
    }
}
