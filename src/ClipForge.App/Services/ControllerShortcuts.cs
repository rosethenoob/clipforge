using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ClipForge.Core.Engine;
using ClipForge.Core.Hotkeys;

namespace ClipForge.App.Services;

/// <summary>
/// The controller save shortcut. The engine reads the controllers (SDL3, like the input overlays), so Xbox,
/// PlayStation, Switch and DirectInput pads all work without Steam Input. This side tells it the shortcut and
/// hears back when it's pressed, or, while Settings records a new one, which buttons are held.
/// </summary>
/// <remarks>
/// The engine forgets the shortcut when it restarts, so it's sent again each time the engine is ready.
/// </remarks>
public sealed class ControllerShortcuts : IDisposable
{
    private readonly EngineSupervisor _engine;
    private ControllerButtons _shortcut;
    private bool _listening;

    /// <summary>Raised (any thread) when the save shortcut is pressed.</summary>
    public event Action? SavePressed;

    /// <summary>Raised (any thread) while listening, each time the buttons held change.</summary>
    public event Action? HeldChanged;

    /// <summary>The buttons held on the controller in use, while listening.</summary>
    public ControllerButtons Held { get; private set; }

    /// <summary>Whether the controller in use is a PlayStation one, so its buttons get its own names.</summary>
    public bool IsPlayStation { get; private set; }

    public ControllerShortcuts(EngineSupervisor engine)
    {
        _engine = engine;
        engine.EventReceived += OnEvent;
        engine.StateChanged += OnStateChanged;
    }

    /// <summary>Sets the save shortcut ("View+RB" or "Share+R1"); empty or unreadable turns it off.</summary>
    public void Apply(string gesture)
    {
        _shortcut = ControllerGesture.TryParse(gesture, out var buttons) ? buttons : ControllerButtons.None;
        _ = SendAsync();
    }

    /// <summary>Starts or stops reporting the buttons held. The shortcut doesn't fire meanwhile.</summary>
    public Task ListenAsync(bool listen)
    {
        _listening = listen;
        Held = ControllerButtons.None;
        return SendAsync();
    }

    private void OnStateChanged()
    {
        if (_engine.State == EngineState.Ready)
            _ = SendAsync();
    }

    private async Task SendAsync()
    {
        if (_engine.State != EngineState.Ready)
            return; // sent when it is
        try
        {
            await _engine.SendAsync("controllerShortcut", new JsonObject { ["buttons"] = (int)_shortcut, ["listen"] = _listening });
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException or InvalidOperationException)
        {
            // The engine is going away; it gets the shortcut again when it's back.
        }
    }

    private void OnEvent(EngineEvent engineEvent)
    {
        switch (engineEvent.Name)
        {
            case "controllerSave":
                SavePressed?.Invoke();
                break;
            case "controllerButtons":
                Held = (ControllerButtons)(engineEvent.Payload["buttons"]?.GetValue<int>() ?? 0);
                IsPlayStation = engineEvent.Payload["playStation"]?.GetValue<bool>() ?? false;
                HeldChanged?.Invoke();
                break;
        }
    }

    public void Dispose()
    {
        _engine.EventReceived -= OnEvent;
        _engine.StateChanged -= OnStateChanged;
    }
}
