using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using ThemeManager.Core.Models;
using ThemeManager.Core.NLP;
using ThemeManager.Core.Services;
using ThemeManager.Integration.Skins;

namespace ThemeManager.WinUI.Services;

public sealed class DesktopWorldRuntime : IDisposable
{
    private readonly DesktopSceneService _scenes;
    private readonly DispatcherQueue _dispatcher;
    private DesktopAtmosphereHost? _atmosphere;
    private DispatcherQueueTimer? _timer;
    private bool _started;
    private bool _transitioning;
    private bool _autoSwitching;

    public DesktopWorldRuntime(DesktopSceneService scenes, DispatcherQueue dispatcher) { _scenes = scenes; _dispatcher = dispatcher; }
    public DesktopVibeAdapter.Atmosphere CurrentAtmosphere { get; private set; } = DesktopVibeAdapter.From("Neutral", 0.08, 0.5);
    public DesktopVibeAdapter.Atmosphere TargetAtmosphere { get; private set; } = DesktopVibeAdapter.From("Neutral", 0.08, 0.5);

    public void Start()
    {
        if (_started) return;
        _started = true;
        VibeSnapshotHub.SnapshotChanged += OnVibeChanged;
        VibeFinderWebState.StateChanged += OnVibeFinderStateChanged;
        _scenes.ActiveSceneChanged += OnSceneChanged;
        _timer = _dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        ApplySnapshot(VibeSnapshotHub.Current);
        PullVibeFinderState();
        _ = StartAtmosphereAsync();
    }

    private async Task StartAtmosphereAsync()
    {
        try
        {
            _atmosphere ??= new DesktopAtmosphereHost(App.LoggerFactory.CreateLogger<DesktopAtmosphereHost>());
            await _atmosphere.StartAsync(_scenes.ActiveScene, CurrentAtmosphere);
            _atmosphere.ApplyScene(_scenes.ActiveScene, CurrentAtmosphere);
        }
        catch (Exception ex)
        {
            App.LoggerFactory.CreateLogger<DesktopWorldRuntime>().LogWarning(ex, "Desktop atmosphere startup failed; widgets will continue normally");
        }
    }

    private void OnVibeFinderStateChanged(object? sender, EventArgs e) { if (_dispatcher.HasThreadAccess) PullVibeFinderState(); else _dispatcher.TryEnqueue(PullVibeFinderState); }

    private void PullVibeFinderState()
    {
        if (!VibeFinderWebState.IsActive && VibeFinderWebState.Profile.Signals <= 0) return;

        var titleArtist = $"{VibeFinderWebState.Title} {VibeFinderWebState.Artist}";
        var signal = VibeAnalyzer.Analyze(titleArtist);
        var atmosphere = DesktopVibeAdapter.From(signal);
        var energy = VibeFinderWebState.IsPlaying ? atmosphere.Energy : atmosphere.Energy * 0.22;
        var mood = signal.HasSignal ? atmosphere.Mood : (VibeFinderWebState.IsPlaying ? "Atmospheric" : "Neutral");
        var warmth = signal.HasSignal ? atmosphere.Warmth : 0.5;

        var profile = VibeFinderWebState.Profile;
        if (profile is { Signals: >= 2 } && !string.IsNullOrWhiteSpace(profile.TopMood))
            mood = profile.TopMood;

        VibeSnapshotHub.Publish(new VibeSnapshot(
            mood,
            Math.Clamp(energy, 0, 1),
            Math.Clamp(warmth, 0, 1),
            "VibeFinder",
            VibeFinderWebState.Title == "—" ? null : VibeFinderWebState.Title,
            VibeFinderWebState.Artist == "—" ? null : VibeFinderWebState.Artist,
            profile));
    }

    private void OnVibeChanged(object? sender, VibeSnapshot snapshot)
    {
        if (_dispatcher.HasThreadAccess) ApplySnapshot(snapshot); else _dispatcher.TryEnqueue(() => ApplySnapshot(snapshot));
    }

    // After any world change (manual or automatic) auto-switch stays quiet for a while, so a world
    // the user just picked is not immediately replaced by one matching the current track's mood.
    private static readonly TimeSpan AutoSwitchCooldown = TimeSpan.FromMinutes(3);
    private DateTime _lastSceneChangeUtc = DateTime.MinValue;

    private void OnSceneChanged(object? sender, DesktopScene? scene)
    {
        _lastSceneChangeUtc = DateTime.UtcNow;
        if (_dispatcher.HasThreadAccess) RecalculateTarget(VibeSnapshotHub.Current); else _dispatcher.TryEnqueue(() => RecalculateTarget(VibeSnapshotHub.Current));
    }

    private void ApplySnapshot(VibeSnapshot snapshot)
    {
        RecalculateTarget(snapshot);
        QueueAutoSwitch(snapshot);
    }

    private void RecalculateTarget(VibeSnapshot snapshot)
    {
        var behavior = _scenes.ActiveScene?.Behavior;
        if (behavior is null)
        {
            TargetAtmosphere = DesktopVibeAdapter.From(snapshot.Mood, snapshot.Energy, snapshot.Warmth);
            _transitioning = true;
            return;
        }

        if (!behavior.ReactToVibeFinder && !behavior.ReactToMedia)
        {
            TargetAtmosphere = ApplySceneEffects(DesktopVibeAdapter.From("Static", 0.05, snapshot.Warmth, behavior.TransitionSeconds));
            _transitioning = true;
            return;
        }

        var energy = behavior.ReactToVibeFinder ? snapshot.Energy : 0.05;
        if (behavior.ReactToMedia && snapshot.Source == "VibeFinder")
            energy = Math.Clamp(energy * Math.Max(0.35, behavior.AudioSensitivity), 0, 1);

        var profile = snapshot.Profile;
        if (profile is { Signals: >= 3 })
        {
            var learnedTheme = profile.TopTheme;
            var learnedAmbience = profile.TopAmbience;

            if (!string.IsNullOrWhiteSpace(learnedTheme))
            {
                if (learnedTheme.Contains("dark", StringComparison.OrdinalIgnoreCase) || learnedTheme.Contains("night", StringComparison.OrdinalIgnoreCase))
                    energy *= 0.88;
                else if (learnedTheme.Contains("bright", StringComparison.OrdinalIgnoreCase) || learnedTheme.Contains("light", StringComparison.OrdinalIgnoreCase))
                    energy = Math.Min(1, energy * 1.08 + 0.03);
                else if (learnedTheme.Contains("minimal", StringComparison.OrdinalIgnoreCase))
                    energy *= 0.94;
            }

            if (!string.IsNullOrWhiteSpace(learnedAmbience))
            {
                if (learnedAmbience.Contains("calm", StringComparison.OrdinalIgnoreCase) || learnedAmbience.Contains("cozy", StringComparison.OrdinalIgnoreCase))
                    energy *= 0.9;
                else if (learnedAmbience.Contains("dynamic", StringComparison.OrdinalIgnoreCase) || learnedAmbience.Contains("neon", StringComparison.OrdinalIgnoreCase))
                    energy = Math.Min(1, energy * 1.06 + 0.02);
            }
        }

        TargetAtmosphere = ApplySceneEffects(DesktopVibeAdapter.From(snapshot.Mood, Math.Clamp(energy, 0, 1), snapshot.Warmth, behavior.TransitionSeconds));
        _transitioning = true;
    }

    private DesktopVibeAdapter.Atmosphere ApplySceneEffects(DesktopVibeAdapter.Atmosphere atmosphere)
    {
        var scene = _scenes.ActiveScene;
        if (scene is null) return atmosphere;

        var glow = scene.Effects.Where(e => e.Enabled && e.Type.Equals("Glow", StringComparison.OrdinalIgnoreCase)).Select(e => e.Intensity).DefaultIfEmpty(0.0).Max();
        var ambient = scene.Effects.Where(e => e.Enabled && e.Type.Equals("AmbientMotion", StringComparison.OrdinalIgnoreCase)).Select(e => e.Intensity).DefaultIfEmpty(0.0).Max();
        var reactive = scene.Effects.Where(e => e.Enabled && (e.Type.Equals("Spectrum", StringComparison.OrdinalIgnoreCase) || e.Type.Equals("Visualizer", StringComparison.OrdinalIgnoreCase))).Select(e => e.Intensity).DefaultIfEmpty(0.0).Max();

        return atmosphere with
        {
            Glow = Math.Clamp(atmosphere.Glow * (0.7 + glow), 0, 1),
            Motion = Math.Clamp(atmosphere.Motion * (0.55 + ambient), 0, 1),
            AudioReactivity = Math.Clamp(atmosphere.AudioReactivity * (0.7 + reactive), 0, 1)
        };
    }

    private void Tick()
    {
        var scene = _scenes.ActiveScene;
        if (scene is null) return;

        var amount = _transitioning ? Math.Clamp(0.25 / Math.Max(0.15, scene.Behavior.TransitionSeconds), 0.04, 0.35) : 0.08;
        CurrentAtmosphere = DesktopVibeAdapter.Blend(CurrentAtmosphere, TargetAtmosphere, amount);
        if (Math.Abs(CurrentAtmosphere.Energy - TargetAtmosphere.Energy) < 0.01 && Math.Abs(CurrentAtmosphere.Warmth - TargetAtmosphere.Warmth) < 0.01) _transitioning = false;

        _atmosphere?.ApplyScene(scene, CurrentAtmosphere);

        if (App.SkinManager is null) return;
        var motion = Math.Clamp(CurrentAtmosphere.Motion * Math.Max(0, scene.Behavior.MotionIntensity), 0, 1);
        // Atmosphere is a presentation effect, never a persisted widget edit.
        // Static worlds retain their exact saved opacity, including transparent cards.
        var reactive = scene.Behavior.ReactToVibeFinder || scene.Behavior.ReactToMedia;
        var multiplier = reactive && scene.Behavior.MotionIntensity > 0
            ? 0.92 + motion * 0.08
            : 1.0;
        foreach (var widget in App.SkinManager.Skins)
        {
            if (widget.Enabled) App.SkinManager.ApplyAtmosphereOpacity(widget, multiplier);
        }
    }

    private void QueueAutoSwitch(VibeSnapshot snapshot)
    {
        if (_autoSwitching) return;
        if (DateTime.UtcNow - _lastSceneChangeUtc < AutoSwitchCooldown) return;
        _ = ApplyAutoSwitchAsync(snapshot);
    }

    private async Task ApplyAutoSwitchAsync(VibeSnapshot snapshot)
    {
        _autoSwitching = true;
        try
        {
            var active = _scenes.ActiveScene;
            if (active is null) return;
            var candidate = WorldAutoSwitchSelector.FindCandidate(snapshot.Mood, snapshot.Profile, active, _scenes.Scenes);
            if (candidate is not null) await WorldActivation.ApplyAsync(candidate);
        }
        catch (Exception ex)
        {
            App.LoggerFactory.CreateLogger<DesktopWorldRuntime>().LogWarning(ex,
                "Automatic world selection could not apply the selected desktop world");
        }
        finally { _autoSwitching = false; }
    }

    public void Dispose()
    {
        if (!_started) return;
        _started = false;
        VibeSnapshotHub.SnapshotChanged -= OnVibeChanged;
        VibeFinderWebState.StateChanged -= OnVibeFinderStateChanged;
        _scenes.ActiveSceneChanged -= OnSceneChanged;
        _timer?.Stop();
        _timer = null;
        if (App.SkinManager is not null)
        {
            foreach (var widget in App.SkinManager.Skins)
                App.SkinManager.ApplyAtmosphereOpacity(widget, 1.0);
        }
        _atmosphere?.Dispose();
        _atmosphere = null;
    }
}
