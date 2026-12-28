using Godot;

namespace GestureSpire.Runtime;

/// <summary>
/// Turns discrete gesture actions into short presses of the game's own input actions
/// (ui_left / ui_right / ui_up / ui_down / ui_select / ui_cancel), the same events the game itself
/// synthesizes for controller and keyboard-only input. Taps are serialized: press, hold, release, small gap.
/// </summary>
internal sealed class ActionInjector
{
    private readonly Queue<StringName> _queue = new();
    private StringName? _active;
    private double _releaseAt = double.NegativeInfinity;
    private double _nextAllowedAt = double.NegativeInfinity;

    public int PendingCount => _queue.Count + (_active != null ? 1 : 0);
    public bool Busy => _active != null;

    public void Enqueue(StringName action)
    {
        _queue.Enqueue(action);
    }

    public void Process(double now, float holdMs)
    {
        if (_active != null && now >= _releaseAt)
        {
            Send(_active, false);
            _active = null;
            _nextAllowedAt = now + 0.035;
        }
        if (_active == null && now >= _nextAllowedAt && _queue.Count > 0)
        {
            _active = _queue.Dequeue();
            Send(_active, true);
            _releaseAt = now + Math.Max(20f, holdMs) / 1000.0;
        }
    }

    /// <summary>Releases the active tap (if any) and drops everything queued. Used on disarm / shutdown.</summary>
    public void ReleaseAll(bool clearQueue = true)
    {
        if (_active != null)
        {
            Send(_active, false);
            _active = null;
        }
        if (clearQueue)
        {
            _queue.Clear();
        }
    }

    private static void Send(StringName action, bool pressed)
    {
        Input.ParseInputEvent(new InputEventAction
        {
            Action = action,
            Pressed = pressed,
        });
    }
}
