using System.Text.Json;
using GestureSpire.Gesture;
using MegaCrit.Sts2.Core.Modding;

namespace GestureSpire.Runtime;

/// <summary>Loads and saves <see cref="GestureSettings"/> as JSON through ModStorage.</summary>
internal static class SettingsStore
{
    private const string FileName = "settings.json";
    private const int CurrentVersion = 3;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static GestureSettings Load(ModStorage storage)
    {
        try
        {
            string? text = storage.ReadText(FileName);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var loaded = JsonSerializer.Deserialize<GestureSettings>(text, Options);
                if (loaded != null)
                {
                    var s = Sanitize(loaded);
                    if (s.Version < CurrentVersion)
                    {
                        // Settings saved by an older build: adopt the newer (shorter) timing defaults while
                        // keeping the user's switches.
                        s.DirectionFirstDelayMs = 300f;
                        s.DirectionRepeatMs = 550f;
                        s.EndTurnHoldMs = 380f;
                        s.PointConfirmMs = 50f;
                        s.PinchConfirmMs = 60f;
                        s.ScissorsConfirmMs = 210f;
                        s.CrossedConfirmMs = 140f;
                        s.OpenPalmConfirmMs = 130f;
                        s.UnknownConfirmMs = 110f;
                        s.DisarmOnLossMs = 2500f;
                        s.SelectCooldownMs = 160f;
                        s.CancelCooldownMs = 220f;
                        s.TapHoldMs = 60f;
                        s.AutoConfirmDelayMs = 240f;
                        s.AutoRearmDelayMs = 1500f;
                        if (s.Version < 3)
                        {
                            s.ScissorsHoldConfirmMs = 350f;
                        }
                        s.Version = CurrentVersion;
                        Save(storage, s);
                        storage.WriteLog($"settings migrated to version {CurrentVersion} (shorter timing defaults)");
                    }
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            storage.WriteLog($"settings load failed: {ex.Message}");
        }
        return new GestureSettings();
    }

    public static bool Save(ModStorage storage, GestureSettings settings)
    {
        try
        {
            var clean = Sanitize(settings.Clone());
            clean.Version = CurrentVersion;
            string json = JsonSerializer.Serialize(clean, Options);
            bool ok = storage.WriteText(FileName, json);
            if (!ok)
            {
                storage.WriteLog("settings save refused by ModStorage");
            }
            return ok;
        }
        catch (Exception ex)
        {
            storage.WriteLog($"settings save failed: {ex.Message}");
            return false;
        }
    }

    public static GestureSettings Sanitize(GestureSettings s)
    {
        s.DirectionFirstDelayMs = Math.Clamp(s.DirectionFirstDelayMs, 100f, 3000f);
        s.DirectionRepeatMs = Math.Clamp(s.DirectionRepeatMs, 150f, 4000f);
        s.DirectionSmoothAlpha = Math.Clamp(s.DirectionSmoothAlpha, 0.05f, 1f);
        s.DirectionHysteresisDeg = Math.Clamp(s.DirectionHysteresisDeg, 0f, 30f);
        s.EndTurnHoldMs = Math.Clamp(s.EndTurnHoldMs, 150f, 3000f);
        s.AutoRearmDelayMs = Math.Clamp(s.AutoRearmDelayMs, 200f, 10000f);
        s.PointConfirmMs = Math.Clamp(s.PointConfirmMs, 10f, 500f);
        s.PinchConfirmMs = Math.Clamp(s.PinchConfirmMs, 20f, 500f);
        s.ScissorsConfirmMs = Math.Clamp(s.ScissorsConfirmMs, 100f, 1000f);
        s.CrossedConfirmMs = Math.Clamp(s.CrossedConfirmMs, 60f, 1000f);
        s.ScissorsHoldConfirmMs = Math.Clamp(s.ScissorsHoldConfirmMs, 120f, 2000f);
        s.AutoConfirmDelayMs = Math.Clamp(s.AutoConfirmDelayMs, 50f, 2000f);
        s.OpenPalmConfirmMs = Math.Clamp(s.OpenPalmConfirmMs, 40f, 600f);
        s.UnknownConfirmMs = Math.Clamp(s.UnknownConfirmMs, 40f, 600f);
        s.DisarmOnLossMs = Math.Clamp(s.DisarmOnLossMs, 500f, 20000f);
        s.SelectCooldownMs = Math.Clamp(s.SelectCooldownMs, 0f, 2000f);
        s.CancelCooldownMs = Math.Clamp(s.CancelCooldownMs, 0f, 2000f);
        s.TapHoldMs = Math.Clamp(s.TapHoldMs, 20f, 300f);
        return s;
    }
}
