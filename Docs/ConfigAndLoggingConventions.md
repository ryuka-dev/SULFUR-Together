# Config & Logging Conventions

How settings and diagnostic logging are organised — and the target shape for a public release.

## Core principle: functional ≠ diagnostic

Keep two things strictly separate:

1. **Functional behaviour** — runs unconditionally. It is *not* a config option the player can turn
   off (e.g. client puppet-combat blocking, attack-animation network sync, damage forwarding). The
   Harmony prefix always does its job; only its *logging* is optional.
2. **Diagnostic logging** — gated behind a `Log*` config flag. Writing log text is pure
   observability; it must never be required for correctness. Which flags default on is set by volume,
   see *Defaults by volume* below.

Anti-pattern (fixed in 5.7-B3b): the `[Npc] TriggerShoot/SetShooting/SetAimTarget` lines were
*ungated* `Log.Info` calls inside functional prefixes. With many enemies active (Plan B wakes large
groups), synchronous file I/O + reflection in those logs hitched the host frame → client stutter.
Every high-frequency log line must sit behind a `Log*` flag.

`Enable*` vs `Log*`: `Enable*` gates *behaviour*; `Log*` gates only *logging*. Never fold the two into
one flag. A switch that a player can turn off must only switch logs (PG-1, PG-1b): behaviour that ships
is always on (`Fixed<T>`), not a `.cfg` entry.

## Defaults by volume

| Kind of line | Example | Default |
|---|---|---|
| Per event: one per hit, enemy, generation step, network message, frame or timer tick | `LogClientHitRequests`, `LogLevelGenTrace`, `LogEnemyPositionDiag`, `LogGameplayProbeSummary` | **OFF** |
| Lifecycle: a few per level or fight | level transitions, the load gate, fight start/end, downed/revive/death, manifest summaries (`LogLevelManifest`, `LogPlayerLifeSync`) | **ON** |

The lifecycle lines are what a player's bug report needs to place the failure (which level, which
transition, who went down), and they cost a handful of lines per level. A lifecycle switch that also
prints a line per event keeps the per-event kinds out (e.g. `[PlayerLife] Received` skips the per-hit
`DamageTakenReport` / `HostDamageRequest` / `RescueProgress`). When a switch turns out to be noisy, split
the noisy part into its own default-off switch (`[PosDiag]` left `LogTeleportDiag` for
`LogEnemyPositionDiag`) instead of turning the lifecycle part off.

**Changing a bind default does not reach existing installs**: BepInEx keeps the value already written
in the `.cfg`. LOG-1 handles this with a one-time revision (`CoopConfig.ApplyLogDefaultsRevision`,
recorded as `logDefaultsRevision` in `coop.json`): a listed switch still at its old default is turned off
once, and a later change the player makes is kept. Moving another switch to default off means adding it
to that list and raising the revision.

## Two audiences, two homes

| Audience | What | Where | Default |
|---|---|---|---|
| Players | A few curated **gameplay options** | In-game UI | sensible per-option |
| You (debugging) | Many **debug log switches** | Config file | per-event OFF, lifecycle ON |

Bug-report flow for end users: *send the log; if it lacks detail, enable the switch named in the reply →
reproduce → send it again.* The default log carries the lifecycle lines and is never flooded.

## Target shape for the public release

- Group every diagnostic log switch under a single **`[Debug]`** config section.
- Add one master **"verbose logging"** toggle, **default OFF**. Standard mod-scene pattern:
  user reports a bug → flips the master toggle (or the specific one you name) → reproduces → sends
  the log file.
- Bind defaults follow *Defaults by volume*: per-event flags **false**, lifecycle flags **true**, so a
  fresh / public install is quiet but still useful in a report. The dev build can flip any of them on in
  the config file when needed.
- **Do not force `Log*` values in `ApplyUnpublishedDevelopmentDefaults`** — forcing them there would
  stomp the config value on every load, defeating the "flip the cfg to debug" workflow. Force only
  *functional* dev defaults there; let `Log*` flags ride their bind defaults so the cfg value
  is respected. (This is exactly what 5.7-B3b changed.)
- Curated gameplay options move to the in-game UI; the config file stays a debug surface.

## BepInEx cfg note

The `## Default value: <x>` line BepInEx writes above each key is the **bind default** (the 3rd arg
of `cfg.Bind`), not the live value. The effective setting is the `Key = <value>` line below it.
After 5.7-B3b the bind defaults of the noisy `Log*` flags are `false`, so the comment and the value
agree.
