using System;
using System.Linq;
using System.Text.Json;
using GpSharp.Data;

namespace OpenGoPro.Client;

public sealed class SettingOptionException(string message) : Exception(message);

public static class SettingOptions
{
    public static object Describe(int settingId)
    {
        var metadata = OpenGoProProtocolCatalog.GetSetting(settingId);
        if (metadata?.ClrType?.IsEnum != true)
            throw new SettingOptionException($"Setting {settingId} has no documented enum options.");

        return new { settingId, name = metadata.Name, options = metadata.Options.Select(option => option.Name).ToArray() };
    }

    public static object Resolve(int settingId, JsonElement option)
    {
        var metadata = OpenGoProProtocolCatalog.GetSetting(settingId);
        if (metadata?.ClrType?.IsEnum == true)
        {
            var name = option.ValueKind == JsonValueKind.String ? option.GetString() : null;
            if (name is null || !metadata.Options.Any(candidate => candidate.Name == name))
                throw new SettingOptionException($"Setting {settingId} requires a documented enum option name. Call get_setting_options for available names.");

            return (Enum)Enum.Parse(metadata.ClrType, name);
        }

        if (option.ValueKind != JsonValueKind.Number || !option.TryGetInt64(out var number) || number < 0)
            throw new SettingOptionException($"Setting {settingId} requires a non-negative integer option; no enum is documented.");
        return number;
    }
}
