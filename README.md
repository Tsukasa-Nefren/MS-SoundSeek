# MS-SoundSeek

[![Build](https://github.com/Tsukasa-Nefren/MS-SoundSeek/actions/workflows/build.yml/badge.svg)](https://github.com/Tsukasa-Nefren/MS-SoundSeek/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

[ModSharp](https://github.com/Kxnrl/modsharp-public) module for CS2 to play SoundEvents (`csgo_music`, `csgo_mega`) from a specific time offset in seconds.

No custom gamedata or workshop addon changes required. Useful for ZE training/boss practice maps where BGM needs to start mid-track.

## Install

Download `MS-SoundSeek.zip` from [Releases](https://github.com/Tsukasa-Nefren/MS-SoundSeek/releases) and extract it to your server directory:

```
game/sharp/modules/MS-SoundSeek/MS-SoundSeek.dll
```

To update without restarting the server, put the new DLL in `game/sharp/modules/MS-SoundSeek/reload/MS-SoundSeek.dll` and change the map.

## Commands

Server-only (`ConVarFlags.Release`). No chat commands are registered.

| Command | Description |
| --- | --- |
| `ms_seek <soundevent> <offsetSec> [fadeInSec=1.5] [volume=1.0]` | Stops the previous seeked sound and plays `<soundevent>` starting at `<offsetSec>`. |
| `ms_seek_layer <soundevent> <offsetSec> [fadeInSec=1.5] [volume=1.0]` | Same as `ms_seek` without stopping existing seeked sounds. |
| `ms_seek_stop` (`ms_seekstop`) | Stops all active sounds and fade timers started by this module. |
| `ms_seek_info <soundevent>` | Prints validity and duration of `<soundevent>`. |

- Pass `0` for `fadeInSec` to disable the fade-in.
- Active sounds and fade timers are stopped automatically on round restart and map change.

## StripperSharp Example

```jsonc
{
    "outputname": "OnPressed",
    "targetname": "Scommand",
    "inputname": "Command",
    "overrideparam": "ms_seek krym.Adjudicatorz-DanZai- 89.4 1.5",
    "delay": 0.9,
    "timestofire": 1
}
```

If the target `csgo_music` event has `stop_all_non_music = 1` and another sound effect fires at `delay: 1.0`, firing `ms_seek` slightly earlier (e.g. `0.9`) avoids cutting off the SFX.

## Notes

`soundstacks_csgo_music.vsndstck` ignores `public.delay`, so this module hooks `GE_SosStartSoundEvent` (`PostEventAbstract` Pre) and appends `_builtins._delay_override` (`0x1E801924`, `SOFTYPE_FLOAT`, value `-offsetSec`) to `packed_params`.

Based on the `_builtins._delay_override` approach from [modsharp-public PR #130](https://github.com/Kxnrl/modsharp-public/pull/130).

## Build

Requires .NET 10 SDK.

```bash
dotnet build MS-SoundSeek.slnx -c Release
```

## License

[MIT](LICENSE)
