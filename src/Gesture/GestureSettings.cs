namespace GestureSpire.Gesture;

/// <summary>User-tunable settings, persisted as JSON through ModStorage.</summary>
public sealed class GestureSettings
{
    /// <summary>Settings schema version (bumped when defaults are migrated for existing settings files).
    /// Missing in older files, so it deserializes as 0 there and triggers the migration.</summary>
    public int Version { get; set; }

    // v3: all timings a bit shorter, plus held-scissors confirm while targeting.

    public bool Enabled { get; set; } = true;

    // Static pointing navigation: while the index finger points in a direction, one focus step is emitted after
    // DirectionFirstDelayMs and then another every DirectionRepeatMs ("walking" one object at a time).
    public float DirectionFirstDelayMs { get; set; } = 300f;
    public float DirectionRepeatMs { get; set; } = 550f;
    public float DirectionSmoothAlpha { get; set; } = 0.45f;
    public float DirectionHysteresisDeg { get; set; } = 10f;

    // Pose confirmation / timing (milliseconds).
    public float EndTurnHoldMs { get; set; } = 380f;
    public float PointConfirmMs { get; set; } = 50f;
    public float PinchConfirmMs { get; set; } = 60f;
    public float ScissorsConfirmMs { get; set; } = 210f;
    public float CrossedConfirmMs { get; set; } = 140f;
    public float OpenPalmConfirmMs { get; set; } = 130f;
    public float UnknownConfirmMs { get; set; } = 110f;
    public float DisarmOnLossMs { get; set; } = 2500f;
    public float SelectCooldownMs { get; set; } = 160f;
    public float CancelCooldownMs { get; set; } = 220f;
    public float TapHoldMs { get; set; } = 60f;

    // While a card / potion is waiting for a target, keeping the scissors pose for this long confirms the target.
    public float ScissorsHoldConfirmMs { get; set; } = 350f;

    // Combat targeting: when a confirmed card / potion has exactly one valid target, confirm it automatically;
    // cards that need no target choice at all (e.g. Defend) are played automatically as well.
    public bool AutoConfirmSingleTarget { get; set; } = true;
    public float AutoConfirmDelayMs { get; set; } = 240f;

    // Safety and UI.
    public bool DisarmOnExternalInput { get; set; } = true;
    public bool AutoRearmAfterMouse { get; set; } = true;
    public float AutoRearmDelayMs { get; set; } = 1500f;
    public bool ShowHud { get; set; } = true;
    public bool Mirror { get; set; } = true;
    public bool DebugLog { get; set; } = false;

    public GestureSettings Clone() => (GestureSettings)MemberwiseClone();
}
