# Scene Transition, Join Flow & Link State

Covers how players load levels together: the host is the authority for **which level and which seed**, and a client never plays in a level/seed the host has not specified. This is the architecture behind Phases 5.3-I → 5.6-LK.

> Companion: `ReverseMapping.md` (the level-transition method chain) and `NetworkingArchitecture.md` (message table). Messages used here: `RunStateUpdate=10`, `HostSceneRequest=11`, `ClientSceneAck=12`, `ClientSceneRefused=13`, `ClientHostGenerationInputRequest=27`, `ClientTransitionRequest=46`.

---

## 1. Core principle

**The host owns "what level + what seed".** A SULFUR level is generated deterministically from `GlobalSettings.ForceLevelSeed` plus the GameManager cross-level exclusion sets (`usedChunksThisRun`, `usedUniqueEventThisRun`, `usedUniqueEventThisEnvironment`). Same graph + seed + used-sets ⇒ identical map (verified: matching generation/runtime hashes). So to put two players in the same instance the client must reproduce the host's **seed and used-sets**, not just the scene name.

Two directions, both keep the host as the single generation authority:
- **Host leads** → host advances, broadcasts `HostSceneRequest`, the client **auto-follows**.
- **Client leads** → the client's own load is intercepted, relayed (`ClientTransitionRequest`), the host performs the transition (host player moves + generates), then the existing finalized broadcast brings the client along.

---

## 2. The level-transition method chain (reverse-engineered)

```
GameManager.GoToLevel(chapterSO, levelIndex, loadingMode, spawn)   // chapter-level entry (hub→combat, F3, death, special jumps)
    └─ StartCoroutine(SwitchLevelRoutine(...))                     // AUTHORITATIVE entry; teardown + Destroy(PlayerObject)
            └─ StartCoroutine(StartLevelRoutineGraph(...))         // sets currentLevelIndex; clears env used-sets only at level 0; generates
GameManager.CompleteLevel()                                        // in-run sub-level advance (NextLevelTrigger / DevTools "complete level")
    └─ OnCompleteLevelRoutine()                                    // Cinematic 0.5s → Loading → currentLevelIndex++ → SwitchLevelRoutine(...)
GameManager.GoToMainMenu(bool)                                     // returns to the SEPARATE MainMenu.unity scene (NOT ChurchHub)
```

Key facts that drive the design:
- **In-run sub-levels advance via `CompleteLevel` → `SwitchLevelRoutine`, NOT `GoToLevel`.** Gating only `GoToLevel` misses in-run advancement (fixed in 5.6-CL by also intercepting `CompleteLevel`).
- `NextLevelTrigger.OnTriggerEnter` is **one-shot** (`triggered=true`): `specificEnvironment==None` → `CompleteLevel()`; `==ChurchHub` → `GoToChurchHub`; else → `GoToLevel(env,0)`.
- The real generation **seed/graph/level come from the `MakerGraphContext`**, not from `GoToLevel`'s args (its `LevelIndex` is often 0 for chapter entry). Captured at generation finalize.
- **ChurchHub (the in-game hub/safe zone) always loads with `loadingMode=Menu`** — "Menu" is NOT a main-menu signal. The actual main menu is `GoToMainMenu` → `MainMenu.unity`.
- The black loading fade is the game's own `UIManager.LoadingFade(bool)` → `LoadingFade.FadeOut(Color.black)`/`FadeIn()` (a single animator bool, self-clearing on level-gen completion).

---

## 3. Generation-input capture (host) — `NetGenerationInputCapture`

The host captures the deterministic generation input so a client can reproduce it:
- **Pending** at `StartLevelRoutineGraph` prefix (stable inputs: chapter/level/usedSets/loadingMode/spawn).
- **Finalized** at the first level-gen node (`LevelGenTracePatches.ResetContext_Post`): real `graphName` (= `MakerGraphContext.Set.name`) + real `graphSeed` (= `context.Seed`). Stored in `LastFinalizedSnapshot`.
- `HostSceneRequest` is built from the **finalized snapshot** (not stale `LocalState`), attaching seed + graph + used-sets.
- Used-sets sync: `NetGameManagerUsedSets` reflects the three GameManager HashSets; the client overwrites them BEFORE `GoToLevel` (`NetManualSceneFollower.ApplyHostUsedSets`).

---

## 4. The client load gate — `NetClientLoadGate`

A static gate (the `GoToLevel`/`CompleteLevel` Harmony prefixes run in a static context). It intercepts the client's own loads and, instead of generating locally, drives a **host-seeded** load.

State machine: `Idle → Waiting → HostDrivenInProgress`. `PendingKind`: `Combat` (waiting to be led to the pending target), `DeathRespawn`.

- **`ShouldInterceptGoToLevel`** (from `GM_GoToLevel_Pre`): bypass on reentry / host-mode / disabled / **not-linked**. When linked: a death-respawn hub → death gate; `Menu` → bypass; **everything else (Combat / Hub / Unknown) → client-led relay** (Phase 5.6-LK-P2 — map type does not decide *whether* a transition works).
- **`TryBeginClientLevelCompleteRelay`** (from `GM_CompleteLevel_Pre`): same, for in-run advancement.
- **Reentry guard** (`BeginHostDrivenLoad`/`EndHostDrivenLoad`): wraps the host-driven/manual `GoToLevel` invoke so the prefix doesn't re-intercept our own follow.
- **Release** (`HasClientLedReleaseRequestLocked`): a client-led wait releases when the host's latest broadcast targets the *exact* pending scene **with a seed** — this is what lets the client lead the host to an arbitrary place (incl. back to a safe zone).
- **Timeout fallback**: a client-led load that the host never leads falls back to a real local load (`InvokeNativeGoToLevel` / `InvokeNativeCompleteLevel` under the reentry guard) so the player is never stuck (`ClientInitiatedLoadTimeoutSeconds`, default 15s).

### Auto-follow (host leads)
`OnHostGenerationInput` → `TryAutoFollow`: when the host broadcasts a combat/hub target with a seed and the client is **linked**, the client drives a host-driven `GoToLevel` with the host's seed/used-sets. Hub follows compare the **seed** too (same `ChurchHub:0` with a different seed = different instance → `HubSeedMismatchReload`).

**One transition at a time (JF-1).** A follow is never started while the client is between levels: `NetLocalTransition` is set when `GameManager.SwitchLevelRoutine` produces its routine and cleared when the new level parks at press-to-continue (`SetAwaitBeforeStartLevel(true)`), or goes `Running` after this transition's `Loading`, or after 90 s. While it is set, `TryAutoFollow` keeps the request in `_deferredFollow` and `Tick` starts it once the level is done. Every new host request clears the kept one first, so only the newest can wait, and a kept request is dropped when the client is no longer connected to a host. A parked client is not in flight: leading it away is AWAIT-3's path (§8b). Before this, a host that left the hub while a client was still loading into it made the client run two transitions at once: the first level's `ShowLevelNode` tail set the game `Running` with no local player (an exception every frame in `ProjectileSystem`, `BatchedNPCRaycasts`, `DistanceLODManager`), and the forced seed was lost, so the level was generated several times with random seeds (rounds 671, 672 on 1.8.0). Not covered: the gate's own drive path and the manual follow do not check the latch; the Endless arena swap does not pass `SwitchLevelRoutine`.

---

## 5. 联机状态 / Link state — `NetLinkState` and the session's life

**One rule (LK-2): a player is in the host's world, or out of the session.** `NetLinkState.ClientLinked` is the single authority for whether a client follows the host and has its own map switches relayed. It is no longer something the player toggles: joining sets it, leaving clears it, and there is no connected-but-not-following state to get stuck in. The host has no switch of its own: hosting means leading.

| What happens | Client | Host |
|---|---|---|
| Join / Steam join / invite | linked at once; the session starts when the handshake completes (`CoopConnection.ClientGotIn`) | |
| Leave / Close room on the page | session ends | room closes, every client is told (LK-5) |
| Going to the main menu (`MainMenuExitPatches`) | session ends (LK-2) | room closes (LK-4) |
| The host closed the room | session ends with a message, no reconnect (LK-5) | |
| The connection is lost | stays linked, keeps reconnecting every 5 s | the client is shown as left |
| A first join that gets no answer | given up with a reason after about 10 s (LK-3) | |

- **Going to the main menu.** A client stops following in the prefix of `GoToMainMenu`, before the fade, and the session ends in the postfix of `OnExitPlay`, after the game has rescued insured drops. A host's room closes at once.
- **"Closed" against "lost" (LK-5).** A host that ends its session disconnects each client with one byte, `SessionClosed = 115`, as the disconnect's data. Without that byte a client treats the end as a lost connection. A client without LK-5 ignores the byte, so the protocol number did not change.
- **Before the client is in, its own loads are its own.** `NetClientLoadGate` intercepts nothing until the handshake has completed once (`not-in-yet`), so a join that hangs cannot hold a level exit.
- **A load held for the host is not lost.** When the session ends while the client's level exit or respawn waits for the host, `TakeHeldLoad` hands it to `CoopConnection.Apply`, which runs it locally once the session is over.

**Safe-zone join (LK-P5):** the host only broadcasts a `HostSceneRequest` on scene-NAME drift, so when both sit in the same-named hub (`ChurchHub:0`, different seeds) it never sends one. A LINKED client's manual follow therefore falls back to the host's **run state** directly (which carries the host's hub scene + seed) instead of requiring a `HostSceneRequest`, reloads to the host seed, and joins the same instance.

---

## 6. Client-led transition relay — `ClientTransitionRequest=46`

When a linked client's load is intercepted (combat exit, in-run `CompleteLevel`, F3 jump, returning to a safe zone):
1. The gate enters `Waiting`, shows the loading fade, and `TryConsumeTransitionRelayDue` throttle-sends `ClientTransitionRequest{chapter,level,mode,spawn,clientCurChapter,clientCurLevel}`.
2. Host `HandleClientTransitionRequest`: validates not-already-there + not-busy + **host-transition guard** (see §8); then `NetManualSceneFollower.TryFollow` runs the host's own `GoToLevel` (host player moves + generates authoritatively, no forced seed).
3. The host's finalized broadcast releases the gated client, which follows with the host's seed.

No same-scene guard: only a linked client ever relays, and a linked client may lead the host anywhere (Phase 5.6-LK).

---

## 7. Death-respawn guard — `NetPlayerLifeManager` + gate `PendingKind.DeathRespawn`

All-players-down used to double-load the client (stale combat request → combat level → hub). Guard:
- On local native death the client arms a death epoch (`NoteLocalDeathRespawnArmed`).
- The hub death respawn is gated and follows whatever destination the host broadcasts **after** that epoch (hub on an all-die, or a combat level if the host F3/teleports), using the host's seed → same instance. Timeout → local hub fallback (`ClientGateDeathRespawnTimeoutSeconds`, default 12s).
- Host suppresses combat re-advertisement during its own death-respawn window.

---

## 8. Loading fade & the both-ends race

- **Loading fade** (`NetLoadingFade`, Phase 5.6-CL): when a client-initiated load is intercepted, show the game's own black `LoadingFade(true)` + loading overlay so the player isn't frozen during the relay round-trip. It self-clears when the host-driven follow's generation completes; `Hide()` is only a timeout/reset safety net.
- **Host transition guard** (`NetHostTransitionGuard`, Phase 5.6-LK-P2): when both players walk into the same exit, the host's own `CompleteLevel` and the client's relay would each generate the next level (two seeds → double load). The guard latches at the earliest point of any host transition (`CompleteLevel`/`GoToLevel`/`SwitchLevelRoutine` prefixes) and clears when the host applies its finalized snapshot; the relay handler **defers** while it is active. 30s safety auto-clear.

---

## 8b. The press-to-continue window (AWAIT-1/2/3)

`LevelGeneration.ShowLevelNode` is the last generation node. It parks on the press-to-continue screen and only
*afterwards* flips the world live:

```csharp
if (env.awaitUserStartLevel && !GlobalSettings.Debug.SkipLevelStartWait) {
    gameManager.SetAwaitBeforeStartLevel(true);
    while (gameManager.awaitingStartLevel) yield return null;   // parked here, indefinitely
}
Physics.simulationMode = FixedUpdate;
gameManager.SetState(GameState.Running);          // until here, GameState is still Loading
gameManager.SetTimeScale(1f);                     // until here, timeScale is 0
loadingOverlay.SetState(Hidden); LoadingFade(false);
for (j...) { npcs[j].enabled = true; aliveNpcs.Add(npcs[j]); }   // enemies were disabled until here
```

So a peer on that screen has a **fully generated map** but reports `GameState=Loading`, runs at `timeScale 0`, and
has no active enemies. Modelling "loading" as one boolean off `GameState` conflated this with "still generating"
and produced three defects:

- **Host parked ⇒ client diverges.** The relay handler deferred on `GameState.Contains("load")`, so a parked host
  refused every relay until the client's 15s timeout fired and it generated its own level. **AWAIT-2**: a parked
  host is led anyway — it has not entered the level, so there is nothing to preserve.
- **Client parked ⇒ stale node runs against the next level.** `StartLevelRoutineGraph` opens with
  `ClearLevel(); SetAwaitBeforeStartLevel(false);`, releasing the *old* node's wait. Nothing stops that coroutine,
  so its tail ran during the new level's teardown: `SetState(Running)` mid-generation, the fresh black fade torn
  off under the still-showing loading overlay, and the previous level's destroyed NPCs re-enabled into
  `aliveNpcs`. **AWAIT-3**: `SwitchLevelRoutine` arms a one-shot abandon and the stale node's next `MoveNext`
  returns false. Everything it would have done is re-applied by the incoming level's own `ShowLevelNode`.
- **Forced seed leaked.** `GlobalSettings.ForceLevelSeed` was written on follow and never cleared, and
  `StartLevelRoutineGraph` only rolls a random seed when it reads 0 — so the timeout fallback above reproduced the
  *previous* level's seed. **SEED-1**: released at generation finalize.

`NetAwaitStartLevel.IsLocalAwaitingStartLevel` is the single query. It is a read-only view of the game's own flag
(the game stays the owner, nothing is mirrored) and **local-only** — every consumer asks about the peer it runs
on, so no protocol change was needed.

## 9. Key files & config

| File | Role |
|------|------|
| `NetClientLoadGate.cs` | The load gate (intercept, auto-follow, client-led relay, death gate, timeouts) |
| `NetLinkState.cs` | 联机状态: whether this client follows the host (`ClientLinked`) |
| `NetManualSceneFollower.cs` | Applies host seed+used-sets and invokes `GoToLevel` under the reentry guard |
| `NetGenerationInputCapture.cs` | Host pending/finalized generation-input snapshots |
| `NetGameManagerUsedSets.cs` | Reflect/read/write the 3 GameManager used-set HashSets |
| `NetClientJoinFlow.cs` | Whether an automatic follow may go ahead (`ClientLinked`), and whether the client has arrived in the host's world |
| `NetLoadingFade.cs` | Native black fade for client-initiated loads |
| `NetHostTransitionGuard.cs` | Both-ends double-generate race guard |
| `NetSceneClassify.cs` / `NetSceneName.cs` | Hub/combat classification + name canonicalization |
| `NetAwaitStartLevel.cs` | The press-to-continue window (§8b) — read-only view of `GameManager.awaitingStartLevel` |
| `AwaitStartLevelPatches.cs` | Retires the abandoned `ShowLevelNode` when a parked peer is led away (§8b) |

Config (group `NetworkSceneAuthority` unless noted): `ClientWaitHostGenerationInputBeforeFirstLoad`, `ClientLoadGateTimeoutSeconds`, `ClientLoadGateRequestIntervalSeconds`, `EnableAutoFollowHostSceneRequest`, `EnableClientTransitionRelay`, `AllowClientInitiatedLevelLoad`, `ClientInitiatedLoadTimeoutSeconds`, `ClientGateDeathRespawnUntilHostHub`, `ClientGateDeathRespawnTimeoutSeconds`, `SyncHostUsedSetsOnManualFollow`. (The link keys, `ClientLinkedByDefault`, `HostLinkedByDefault` and `ClientJoinMode` are gone with LK-2; `CoopSettingsStore` prunes them from an existing `.cfg`.) Seed match: `EnableLevelSeedAuthority` / `RequireSameLevelSeedForSceneMatch` (group `NetworkLevelSeed`).

---

## 10. Known gaps / future

- A host in a boss fight can be pulled out by a client relay (no boss-active guard) — accepted because boss rooms have no exit.
- The future host/permission UI (ping/connect, "client may advance to next level" vs "client may F3 to any level") will replace config toggles; the relay already treats permission as a separate concern from map type.
