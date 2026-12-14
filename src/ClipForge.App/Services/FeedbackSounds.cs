using System;
using System.Collections.Generic;
using System.IO;
using System.Media;
using System.Windows.Media;
using ClipForge.Core.Settings;

namespace ClipForge.App.Services;

public enum SoundEvent { ClipSaved, SaveFailed, MicMuted, MicUnmuted }

/// <summary>
/// Short confirmation sounds for saves and mic mute.
/// </summary>
/// <remarks>
/// WHY: the overlay can't draw over exclusive-fullscreen games, so a sound is
/// the only feedback that always reaches the player.
/// The built-in sounds are synthesised in memory at startup (a few KB of
/// PCM), so there are no asset files and nothing to license. Users can pick
/// their own .wav/.mp3/.wma per event; those play through WPF's MediaPlayer
/// (which handles all three). A missing or broken file falls back to the
/// built-in sound and is reported once, so a moved file never means silence.
/// LIMITATION: sounds play on the default output device, so the replay
/// buffer's device loopback (Device game-sound mode) can record them.
/// </remarks>
public sealed class FeedbackSounds
{
    private const int SampleRate = 44100;

    // Tone recipes: (frequency Hz, seconds); 0 Hz is a pause.
    private static readonly Dictionary<SoundEvent, (double, double)[]> Recipes = new()
    {
        [SoundEvent.ClipSaved] = [(660, 0.07), (0, 0.02), (880, 0.12)],
        [SoundEvent.SaveFailed] = [(300, 0.12), (0, 0.06), (300, 0.16)],
        [SoundEvent.MicMuted] = [(620, 0.06), (420, 0.09)],
        [SoundEvent.MicUnmuted] = [(420, 0.06), (620, 0.09)],
    };

    // SoundPlayer has no volume control, so the built-in WAVs are rendered
    // at the chosen volume and cached per (event, volume).
    private readonly Dictionary<(SoundEvent, int), byte[]> _builtIn = new();
    private int _volume = 35;
    private readonly HashSet<string> _reportedBroken = new(StringComparer.OrdinalIgnoreCase);
    private MediaPlayer? _player;

    /// <summary>Raised once per broken custom file, for the activity log.</summary>
    public event Action<string>? CustomSoundFailed;

    /// <summary>Plays the sound for <paramref name="soundEvent"/> per settings. Call on the UI thread.</summary>
    public void Play(SoundEvent soundEvent, GeneralSettings settings)
    {
        if (!settings.PlaySaveSound)
            return;
        Play(soundEvent, Choice(soundEvent, settings.Sounds), settings.SoundVolume);
    }

    /// <summary>Plays a specific choice ("" built-in, "none", or a file path), e.g. for the Settings test button.</summary>
    public void Play(SoundEvent soundEvent, string choice, int volume)
    {
        _volume = Math.Clamp(volume, 0, 100);
        if (choice == SoundSettings.Silent || _volume == 0)
            return;
        if (choice != SoundSettings.BuiltIn && TryPlayFile(choice))
            return;
        PlayBuiltIn(soundEvent);
    }

    public static string Choice(SoundEvent soundEvent, SoundSettings sounds) => soundEvent switch
    {
        SoundEvent.ClipSaved => sounds.ClipSaved,
        SoundEvent.SaveFailed => sounds.SaveFailed,
        SoundEvent.MicMuted => sounds.MicMuted,
        _ => sounds.MicUnmuted,
    };

    private void PlayBuiltIn(SoundEvent soundEvent)
    {
        try
        {
            // SoundPlayer.Play is asynchronous and doesn't block the caller.
            if (!_builtIn.TryGetValue((soundEvent, _volume), out var wav))
                _builtIn[(soundEvent, _volume)] = wav = Synthesize(_volume / 100.0, Recipes[soundEvent]);
            using var player = new SoundPlayer(new MemoryStream(wav));
            player.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // No audio device at all; feedback sounds are best-effort.
        }
    }

    private bool TryPlayFile(string path)
    {
        if (!File.Exists(path))
        {
            ReportBroken(path, "the file is missing");
            return false;
        }
        try
        {
            _player ??= CreatePlayer();
            _player.Open(new Uri(path, UriKind.Absolute));
            _player.Volume = _volume / 100.0;
            _player.Play();
            return true;
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException or IOException)
        {
            ReportBroken(path, ex.Message);
            return false;
        }
    }

    private MediaPlayer CreatePlayer()
    {
        var player = new MediaPlayer();
        player.MediaFailed += (_, args) =>
        {
            if (player.Source is { } source)
                ReportBroken(source.LocalPath, args.ErrorException?.Message ?? "it couldn't be played");
        };
        return player;
    }

    private void ReportBroken(string path, string reason)
    {
        if (_reportedBroken.Add(path))
            CustomSoundFailed?.Invoke($"Couldn't play the sound {Path.GetFileName(path)} ({reason}). Using the built-in sound instead.");
    }

    // 16-bit mono PCM WAV made of (frequency, seconds) segments; frequency 0
    // is a pause. Each tone gets a 5 ms fade in/out so it doesn't click.
    private static byte[] Synthesize(double gain, (double Frequency, double Seconds)[] segments)
    {
        var samples = new List<short>();
        foreach (var (frequency, seconds) in segments)
        {
            var count = (int)(SampleRate * seconds);
            var fade = Math.Min(count / 2, SampleRate / 200);
            for (var i = 0; i < count; i++)
            {
                var envelope = Math.Min(1.0, Math.Min(i, count - 1 - i) / (double)Math.Max(1, fade));
                var value = frequency <= 0 ? 0 : Math.Sin(2 * Math.PI * frequency * i / SampleRate) * 0.3 * gain * envelope;
                samples.Add((short)(value * short.MaxValue));
            }
        }
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var dataBytes = samples.Count * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);  // PCM
        writer.Write((short)1);  // mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        foreach (var sample in samples)
            writer.Write(sample);
        writer.Flush();
        return stream.ToArray();
    }
}
