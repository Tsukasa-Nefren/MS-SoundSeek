using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Sharp.Shared;
using Sharp.Shared.Enums;
using Sharp.Shared.GameEntities;
using Sharp.Shared.HookParams;
using Sharp.Shared.Listeners;
using Sharp.Shared.Managers;
using Sharp.Shared.Types;
using Sharp.Shared.Units;

namespace MS.SoundSeek;

/// <summary>
/// ModSharp module that enables starting any CS2 SoundEvent (both <c>csgo_music</c> and <c>csgo_mega</c>)
/// from an arbitrary playback offset in seconds, with optional smooth fade-in and automatic round-restart cleanup.
/// </summary>
public sealed class SoundSeekModule : IModSharpModule, IGameListener
{
    public string DisplayName   => "MS-SoundSeek";
    public string DisplayAuthor => "Tsukasa-Nefren";
    public int ListenerVersion  => IGameListener.ApiVersion;
    public int ListenerPriority => 0;

    private const string LogPrefix = "[MS-SoundSeek]";

    private const float DefaultFadeInSeconds = 1.5f;
    private const float MinFadeInSeconds     = 0.05f; // Fades shorter than this are skipped.
    private const float MaxFadeInSeconds     = 120f;
    private const int   FadeSteps            = 20;

    // MurmurHash2Lowercase("_builtins._delay_override", seed=0x31415926) = 0x1E801924 (little-endian)
    // Packed SOS field header: [uint32 hash][uint8 SOFTYPE_FLOAT=0x08][uint8 size=0x04][uint8 pad=0x00]
    private static readonly byte[] BuiltinsDelayOverrideHeader = [0x24, 0x19, 0x80, 0x1E, 0x08, 0x04, 0x00];

    private readonly ILogger<SoundSeekModule> _logger;
    private readonly IModSharp _modSharp;
    private readonly IHookManager _hooks;
    private readonly ISoundManager _sounds;
    private readonly IConVarManager _convars;

    // Pending GE_SosStartSoundEvent packed_params overrides keyed by lower 32-bit soundevent_guid.
    private readonly Dictionary<int, float> _pendingOffsets = new();
    private readonly List<SoundOpEventGuid> _activeGuids = new();
    private readonly HashSet<Guid> _activeTimers = new();

    public SoundSeekModule(
        ISharedSystem sharedSystem,
        string dllPath,
        string sharpPath,
        Version version,
        IConfiguration coreConfiguration,
        bool hotReload)
    {
        _logger   = sharedSystem.GetLoggerFactory().CreateLogger<SoundSeekModule>();
        _modSharp = sharedSystem.GetModSharp();
        _hooks    = sharedSystem.GetHookManager();
        _sounds   = sharedSystem.GetSoundManager();
        _convars  = sharedSystem.GetConVarManager();
    }

    public bool Init()
    {
        _hooks.PostEventAbstract.InstallHookPre(OnPostEventAbstract);
        _modSharp.HookNetMessage(ProtobufNetMessageType.GE_SosStartSoundEvent);
        _modSharp.InstallGameListener(this);

        _convars.CreateServerCommand(
            "ms_seek",
            OnServerSeek,
            "Start a SoundEvent from <offsetSec> (stops previous active seeked sound): ms_seek <soundevent> <offsetSec> [fadeInSec=1.5] [volume=1.0]",
            ConVarFlags.Release);

        _convars.CreateServerCommand(
            "ms_seek_layer",
            OnServerSeekLayer,
            "Start a SoundEvent from <offsetSec> without stopping previous seeked sounds: ms_seek_layer <soundevent> <offsetSec> [fadeInSec=1.5] [volume=1.0]",
            ConVarFlags.Release);

        _convars.CreateServerCommand(
            "ms_seek_stop",
            OnServerSeekStop,
            "Stop all active SoundEvents started by MS-SoundSeek",
            ConVarFlags.Release);

        _convars.CreateServerCommand(
            "ms_seekstop",
            OnServerSeekStop,
            "Alias for ms_seek_stop",
            ConVarFlags.Release);

        _convars.CreateServerCommand(
            "ms_seek_info",
            OnServerSeekInfo,
            "Print validity and duration of a SoundEvent: ms_seek_info <soundevent>",
            ConVarFlags.Release);

        _logger.LogInformation("{Prefix} Initialized.", LogPrefix);
        return true;
    }

    public void Shutdown()
    {
        StopAllActive("Shutdown");

        _modSharp.RemoveGameListener(this);
        _hooks.PostEventAbstract.RemoveHookPre(OnPostEventAbstract);

        _convars.ReleaseServerCommandCallback("ms_seek", OnServerSeek);
        _convars.ReleaseServerCommandCallback("ms_seek_layer", OnServerSeekLayer);
        _convars.ReleaseServerCommandCallback("ms_seek_stop", OnServerSeekStop);
        _convars.ReleaseServerCommandCallback("ms_seekstop", OnServerSeekStop);
        _convars.ReleaseServerCommandCallback("ms_seek_info", OnServerSeekInfo);

        _logger.LogInformation("{Prefix} Shutdown complete.", LogPrefix);
    }

    public void OnRoundRestart()   => StopAllActive("OnRoundRestart");
    public void OnRoundRestarted() => StopAllActive("OnRoundRestarted");
    public void OnGameDeactivate() => StopAllActive("OnGameDeactivate");

    /// <summary>
    /// Starts a SoundEvent from <paramref name="offsetSeconds"/> with an optional smooth ease-in fade-in.
    /// </summary>
    /// <returns>The started sound's guid, or <c>default</c> (invalid) if the sound could not be started.</returns>
    public SoundOpEventGuid StartSoundEventAtOffset(
        string soundEvent,
        float offsetSeconds,
        float fadeInSeconds = DefaultFadeInSeconds,
        float volume = 1.0f,
        bool stopPrevious = true,
        IBaseEntity? entity = null,
        RecipientFilter filter = default)
    {
        if (string.IsNullOrWhiteSpace(soundEvent))
        {
            _logger.LogWarning("{Prefix} SoundEvent name must not be empty.", LogPrefix);
            return default;
        }

        if (!float.IsFinite(offsetSeconds) || offsetSeconds < 0f)
        {
            offsetSeconds = 0f;
        }

        fadeInSeconds = !float.IsFinite(fadeInSeconds) || fadeInSeconds < 0f
            ? 0f
            : MathF.Min(fadeInSeconds, MaxFadeInSeconds);

        if (!float.IsFinite(volume) || volume < 0f)
        {
            volume = 1.0f;
        }

        if (stopPrevious)
        {
            StopAllActive("NewSeek");
        }

        bool doFade   = fadeInSeconds > MinFadeInSeconds && volume > 0f;
        float initVol = doFade ? 0.0f : volume;

        var guid = _sounds.StartSoundEvent(soundEvent, entity, initVol, filter);
        if (!guid.IsValid())
        {
            _logger.LogWarning("{Prefix} Failed to start SoundEvent '{SoundEvent}'.", LogPrefix, soundEvent);
            return default;
        }

        var guid32 = GetGuid32(guid);

        // Re-used guid (stale entry): replace instead of tracking it twice.
        if (_activeGuids.Contains(guid))
        {
            _logger.LogDebug("{Prefix} Duplicate guid32={Guid32} detected; refreshing tracking state.", LogPrefix, guid32);
        }
        else
        {
            _activeGuids.Add(guid);
        }

        if (offsetSeconds > 0f)
        {
            _pendingOffsets[guid32] = offsetSeconds;
        }
        else
        {
            _pendingOffsets.Remove(guid32);
        }

        if (doFade)
        {
            ScheduleFadeIn(guid, 0.0f, volume, fadeInSeconds, filter);
        }

        return guid;
    }

    /// <summary>
    /// Stops all active SoundEvents and cancels any pending fade-in timers started by this module.
    /// </summary>
    public void StopAllActive(string reason = "Manual")
    {
        if (_activeTimers.Count > 0)
        {
            foreach (var timerId in _activeTimers.ToArray())
            {
                try { _modSharp.StopTimer(timerId); }
                catch (Exception ex) { _logger.LogDebug(ex, "{Prefix} Failed to stop timer {TimerId}.", LogPrefix, timerId); }
            }
            _activeTimers.Clear();
        }

        if (_activeGuids.Count > 0)
        {
            foreach (var guid in _activeGuids)
            {
                if (!guid.IsValid())
                {
                    continue;
                }

                try { _sounds.StopSoundEvent(guid); }
                catch (Exception ex) { _logger.LogDebug(ex, "{Prefix} Failed to stop sound guid32={Guid32}.", LogPrefix, GetGuid32(guid)); }
            }

            _logger.LogDebug("{Prefix} Stopped {Count} active sound(s) ({Reason}).", LogPrefix, _activeGuids.Count, reason);
            _activeGuids.Clear();
        }

        _pendingOffsets.Clear();
    }

    private void ScheduleFadeIn(SoundOpEventGuid guid, float fromVol, float toVol, float durationSec, RecipientFilter filter)
    {
        float stepDt = durationSec / FadeSteps;

        for (int i = 1; i <= FadeSteps; i++)
        {
            float t   = (float)i / FadeSteps;
            float vol = fromVol + (toVol - fromVol) * (t * t); // Quadratic ease-in

            Guid timerId = default;
            timerId = _modSharp.PushTimer(() =>
            {
                // The timer has fired: it no longer needs to be cancelled later.
                _activeTimers.Remove(timerId);

                if (_activeGuids.Contains(guid) && guid.IsValid())
                {
                    _sounds.SetSoundEventParam(guid, "volume", vol, filter);
                }
            }, stepDt * i);

            _activeTimers.Add(timerId);
        }
    }

    private HookReturnValue<NetworkReceiver> OnPostEventAbstract(
        IPostEventAbstractHookParams param,
        HookReturnValue<NetworkReceiver> previousResult)
    {
        if (param.MsgId != ProtobufNetMessageType.GE_SosStartSoundEvent || _pendingOffsets.Count == 0)
        {
            return default;
        }

        var guid32 = param.Data.ReadInt32("soundevent_guid") ?? -1;
        if (!_pendingOffsets.Remove(guid32, out var offsetSec))
        {
            return default;
        }

        var existing = param.Data.ReadBytes("packed_params") ?? [];

        // Never inject the override twice (e.g. another module / a previous pass already added it).
        if (existing.AsSpan().IndexOf(BuiltinsDelayOverrideHeader) >= 0)
        {
            return default;
        }

        var delayParam = BuildFloatParam(BuiltinsDelayOverrideHeader, -offsetSec);
        var merged     = new byte[existing.Length + delayParam.Length];
        existing.CopyTo(merged, 0);
        delayParam.CopyTo(merged, existing.Length);

        if (!param.Data.SetBytes("packed_params", merged))
        {
            _logger.LogWarning("{Prefix} Failed to write packed_params for guid32={Guid32}.", LogPrefix, guid32);
        }

        return new HookReturnValue<NetworkReceiver>(EHookAction.Ignored);
    }

    private ECommandAction OnServerSeek(StringCommand command)      => HandleServerSeek(command, stopPrevious: true);
    private ECommandAction OnServerSeekLayer(StringCommand command) => HandleServerSeek(command, stopPrevious: false);

    private ECommandAction HandleServerSeek(StringCommand command, bool stopPrevious)
    {
        var cmdName = stopPrevious ? "ms_seek" : "ms_seek_layer";
        var usage   = $"{LogPrefix} Usage: {cmdName} <soundevent> <offsetSec> [fadeInSec={DefaultFadeInSeconds:0.0}] [volume=1.0]";

        if (command.ArgCount < 2)
        {
            _logger.LogInformation("{Usage}", usage);
            return ECommandAction.Stopped;
        }

        var soundEvent = command.GetArg(1);

        if (!TryParseFloat(command.GetArg(2), out var offsetSec) || offsetSec < 0f)
        {
            _logger.LogWarning("{Prefix} Invalid offset '{Value}' (must be a number >= 0).", LogPrefix, command.GetArg(2));
            _logger.LogInformation("{Usage}", usage);
            return ECommandAction.Stopped;
        }

        float fadeIn = DefaultFadeInSeconds;
        float volume = 1.0f;

        if (command.ArgCount >= 3 && (!TryParseFloat(command.GetArg(3), out fadeIn) || fadeIn < 0f))
        {
            _logger.LogWarning("{Prefix} Invalid fadeInSec '{Value}' (must be a number >= 0).", LogPrefix, command.GetArg(3));
            return ECommandAction.Stopped;
        }

        if (command.ArgCount >= 4 && (!TryParseFloat(command.GetArg(4), out volume) || volume < 0f))
        {
            _logger.LogWarning("{Prefix} Invalid volume '{Value}' (must be a number >= 0).", LogPrefix, command.GetArg(4));
            return ECommandAction.Stopped;
        }

        if (!_sounds.IsSoundEventValid(soundEvent))
        {
            _logger.LogWarning("{Prefix} Invalid SoundEvent: '{SoundEvent}'", LogPrefix, soundEvent);
            return ECommandAction.Stopped;
        }

        float duration = _sounds.GetSoundDuration(soundEvent);
        if (duration > 0f && offsetSec >= duration)
        {
            _logger.LogWarning("{Prefix} Offset {Offset:F2}s exceeds duration {Duration:F2}s of '{SoundEvent}'.",
                LogPrefix, offsetSec, duration, soundEvent);
            return ECommandAction.Stopped;
        }

        StartSoundEventAtOffset(soundEvent, offsetSec, fadeIn, volume, stopPrevious);
        return ECommandAction.Stopped;
    }

    private ECommandAction OnServerSeekStop(StringCommand command)
    {
        StopAllActive("ms_seek_stop");
        return ECommandAction.Stopped;
    }

    private ECommandAction OnServerSeekInfo(StringCommand command)
    {
        if (command.ArgCount < 1)
        {
            _logger.LogInformation("{Prefix} Usage: ms_seek_info <soundevent>", LogPrefix);
            return ECommandAction.Stopped;
        }

        var soundEvent = command.GetArg(1);
        bool valid     = _sounds.IsSoundEventValid(soundEvent);
        float duration = valid ? _sounds.GetSoundDuration(soundEvent) : -1f;

        _logger.LogInformation("{Prefix} '{SoundEvent}' valid={Valid} duration={Duration:F3}s",
            LogPrefix, soundEvent, valid, duration);
        return ECommandAction.Stopped;
    }

    private static bool TryParseFloat(string text, out float value)
        => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static int GetGuid32(SoundOpEventGuid guid) => (int)((ulong)(long)guid & 0xFFFFFFFFUL);

    private static byte[] BuildFloatParam(byte[] header, float value)
    {
        var result = new byte[header.Length + sizeof(float)];
        header.CopyTo(result, 0);
        BitConverter.TryWriteBytes(result.AsSpan(header.Length), value);
        return result;
    }
}
