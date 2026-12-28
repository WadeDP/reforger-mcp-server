# Scripted motion, video and cues

Load this only for animation, recorded motion, video, particles or spatial sound. General Workbench rules are in [Workbench operations](workbench-workflow.md).

Prefer a screenshot for static questions. Use `capture_video` only when motion, timing or a full playback review is needed. Select the intended window through `capture_windows`. Supply durationMs for ordinary real-time video of any configured editor or game window. Inspect the returned MP4 and held-frame count. Keep its review.html and frames.json alongside it.

For existing CinematicEntity scenes use `workbench_animation` with scene in embedded Play. Playing may run authored actions. For custom object events, create a clip with exact named targets or local .xob meshes, ordered keys and named cues. Check the export, then seek with clip and origin to establish a session. Inspect the actual poses. For full motion use `capture_video` with processId and animationSession. Review the MP4, frame map and key/cue timing. For isolated questions seek and inspect a screenshot. Correct only the offending keys, create a new revision and compare. Replay in real time to verify cues, then stop the session to release props. Silent video renders skip cue delivery. Keep mission triggers, physics and multiplayer authority in the owning addon.

## Record simulated motion

For a driven vehicle or a physics drop use `workbench_animation_record`. For human recording press F7 in gameplay or Game Master in embedded Play, then use the clickable Motion recorder. It stays hidden over other menus. Install the native F7 action with an additive `GlobalContext` reference (`ActionRefs +{ ... }`), preserve existing mappings and restart Workbench. Avoid a separate high-priority context that can block movement. Verify Lobby clicks and on-foot movement and look before and after closing F7. Check `available`, `bar`, `presses`, `forward` and `look` via studio status. Keep one MotionRecorder in the world with Auto Record off. Choose My vehicle, aim at an existing prop or vehicle, or create a temporary drop above the crosshair. For reusable drops edit Prop drops on MotionRecorder in Workbench. Use a .xob or .et root model. In Play choose Copy prop to sample a model and then drop it elsewhere. Use studio command sources to discover current source IDs. Use Until stopped (MCP durationMs=0) for manual capture. The original vehicle remains selected through seat changes or player loss. Driver protection requires authority. Check driverProtected during capture. Stop and save selects the new take. Long manual sessions roll into separate files at about ten minutes. RST4 captures native vehicle impact events for spatial replay. Check impacts in the recorder status, impactFrames on import and impactSounds/impactFailures on Studio playback. Test near the path with playback collisions disabled. Older vehicle takes and unreported hard stops use estimated impacts. Play, scrub, set in/out and Save cut in the menu. A cut is a separate file. Use action=takes for recent profile recordings, action=studio with command=status for selection and preview, and import with its selected $profile: path or file=latest. Do not assume the newest file belongs to the user if you ran tests. Preserve manual player movement. Export its Game component once into a test addon, attach it to a named GenericEntity such as MotionRecorder and enter embedded Play. Start with the exact entity name for AI or manual driving, or @vehicle to wait for the local occupied vehicle. Leave movement to the driver. Auto Record on the component also works without a live connection. Use drop only in a clear test area. Check mesh contact with terrain. Scenery may need an explicit box or sphere proxy.

Confirm status is saved before leaving Play. Import the absolute profile take path with a clip name, inspect sample gaps and reduction error, then use animation.clip and origin for normal preview. Retain the raw take for trimming. Compare impact, rotation, end pose and collision. For wheeled vehicles and helicopters use the actual .et prefab. RST2 and RST3 import it automatically. For drivers and passengers, use RST3 with the current recorder. Have riders seated before motion. Verify crew on import, then check native occupants after entry, on seek, at the end and after cleanup. A seat is its compartment name plus its zero-based index among duplicates. Preserve crew on edits and trims. For older clips only add known or explicitly inferred character prefabs and label assumptions. Character prefabs omit per-player appearance changes. For older RST1 takes confirm the original vehicle and supply vehicle on import. Use engine auto, on or off. Legacy inputs are estimated. Test already-running and cold starts separately. Inspect live engineOn, rpm and wheels. Native car revs settle from idle on a live start. For a helicopter check spinningRotors and secondRotorRpm as well as main rpm during real-time flight. Use a midair trim to verify fast airborne startup. Pausing, seeking and finishing stop the engine. Confirm sound, contact effects and smoothness separately. Avoid polling during motion checks. Use collision off for a visual review. Remove the authoring recorder from the release world.

## Reusable timeline clips

For reusable object animations, install the exported `player` and `definition` scripts once in the owning addon's Scripts/Game. Keep one version of each across all active addons. Add each exported `config` and `configMeta` under Configs/Timelines and select the returned `resource` on the mission's playback component. A new clip needs only that data pair. Preserve GUIDs and paths. After adding assets verify the saved addon resourceDatabase.rdb contains each new prefab and clip before starting fresh clients. If the editor resolves a new resource but clients report an invalid prefab GUID, save authored work and reopen Workbench with the same project and addons. Recheck the index and client logs. Server playback alone cannot verify presentation.

For multiplayer object timelines, preserve the server revision and start timestamp on a relevant anchor. Revision zero stays idle. For positive elapsed time, subtract the authored delay, seek silently, and resume only while time remains. Never replay missed cues on join. Verify the initial pose and cue counters with a fresh client after settlement. Test joining mid-clip and before activation separately. Match the final character and vehicle collision layers, and distinguish cue delivery from an audible sound.

## Collision modes

Use `collision` at clip level or override it on each spawned mesh track. New meshes default to `"both"`. Choose `"moving"` for collision only before the final frame, `"settled"` for static collision only at the end, or `"off"` for visuals only. Named world entities stay visual. Legacy track solidAtEnd true selects settled and false selects off. Replace that field to opt into a new mode. Previously saved clip IDs retain their original behavior.

A moving track reuses a movable body in SimulationState.COLLISION and drives its pose from keys. The final pose (including a silent end seek) swaps it for a static body or removes it. Inspect `solid` and `body` in preview poses. Seeking changes collision even when effects are muted. Use off for a purely visual review. Check embedded mesh geometry, trace character and vehicle layers during motion and after settlement, and leave room for the full path. This does not model momentum, impact damage or automatic AI rerouting. On a dedicated server run the same timed motion when any track has moving collision. If only settled collision is needed, bind and seek once at the deadline. Reconstruct late joins from the replicated start timestamp.

Keep audio tails short by setting each cue's lifetimeMs to clip duration plus desired tail minus cue time.

## Particle and sound cues

For varied ambience in `workbench_animation` create, supply `spec.patterns` entries with name, seed, startMs, count, minGapMs, maxGapMs and choices. Each choice is an ordinary fx object including p. The compiler bakes a single ordered cue list shared by preview and all peers. Keep the original recipe for revisions. Use tracks=[] for effects only. Add a plain final cue to define duration. Verify particle placement, audio lifetime and peak overlap. The total limit is 64 cues per clip. No client-side randomization or gameplay changes.

Add optional `fx` to a named cue. Use a GUID-qualified base-game `.ptc` for particles, a base-game `.acp` with its exact `event` for spatial audio, or both. Prefer stock sounds. Trace the ACP and event together in a vanilla prefab or script with PAK search. Verify both in Play before choosing custom assets. For example, the small brick destruction component pairs these resources.

```json
{
  "ms": 1350,
  "name": "FirstImpact",
  "fx": {
    "p": [
      0,
      -0.6,
      0
    ],
    "target": "Rock_01",
    "particle": "{B0D882F853DE2783}Particles/Enviroment/Building_Explosion_Smoke.ptc",
    "size": 0.2,
    "sound": "{53CB8C37D0722255}Sounds/Destruction/Buildings/Destruction_Buildings_Brick_Small.acp",
    "event": "SOUND_BUILDING_DESTRUCTION",
    "lifetimeMs": 5000
  }
}
```

`p` is a required world-axis offset in metres from the clip origin or the selected track at the cue. Omit target for stationary FX. Size scales particle size and velocity. Lifetime caps the one-shot in milliseconds. Use real-time Play to check particleStarts, soundStarts, effectFailures and liveParticles/liveSounds during the cue. Confirm placement visually. A handle alone does not prove audibility. Check audioOutputVolume alongside liveSounds. Report silent output separately and preserve user volume settings. Pause freezes motion only. Stop, seek and replay clear active effects. For a full FX pass use ordinary live video with durationMs. The MP4 is silent and frame-stepped renders suppress FX. For a smaller contact puff, use {2647741E60BE9355}Particles/Enviroment/Hit_dirt_enter_01.ptc from dirt.gamemat.

For GC Lobby, use the GC Missions event workflow. A server-side Area Condition targeting Players can run Play Timeline on a named replicated anchor during Match. Package the exported player once and the clip and concrete component in the mission addon. Never use a client cue to change authoritative match state.
