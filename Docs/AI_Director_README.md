# VGuns: Telemetry, AI Camera Director and Live Stream

All of this starts by itself. You don't add anything to a scene: `BroadcastHub` boots on play
(`[RuntimeInitializeOnLoadMethod]`) and starts a session whenever the gameplay level loads.

```
Game scripts ──GameEventBus.Raise()──► GameStateTracker ──features──► DirectorAI (utility scoring + shot grammar)
     │                                        │                               │
     │                                        ▼                               ▼
     └────────────────────────────► TelemetryRecorder (CSV)        SpectatorRig (broadcast camera)
                                                                              │ JPEG frames
                                    AIPanel (in headset) ◄── state ──► BroadcastServer :8080 ──► browser
```

## 1. Telemetry: one new folder per session

Each run of the level writes `session_YYYYMMDD_HHMMSS/`:

| File | Content |
|---|---|
| `session_info.csv` | device, XR runtime, scene, model version, stream URL |
| `events.csv` | every game event: shots, reloads, hits, kills, multi-kills, deaths, waves, bullet time, pauses, camera cuts, viewer overrides/ratings |
| `frames.csv` | 10 Hz samples: head pose, head speed, health, enemies, nearest enemy, kills, intensity, active camera |
| `director_ticks.csv` | 5 Hz: the 20 model features, model probabilities, rule-baseline probabilities, AI choice, final choice, human label |
| `camera_decisions.csv` | every cut: from → to, trigger event, source (AI / Viewer / Rule), confidence, how long the previous shot was held, reason |
| `ratings.csv` | 👍/👎 from viewers |
| `camera_taxonomy.csv` | the shot taxonomy |
| `summary.csv` | written when the session ends: kills, accuracy, cuts/min, average shot length, screen-time split, event→cut latency, agreement and approval |

**Where they are saved**

| Running in | Folder |
|---|---|
| Unity Editor | `VGuns-Unity-VR/Telemetry/` (project root, next to `Assets/`) |
| Windows/Linux build | `Telemetry/` next to the .exe |
| Quest (Android) | `/sdcard/Android/data/<package>/files/Telemetry/` |

The easiest way on any platform: the web viewer has a **Telemetry sessions** panel with download links for every CSV.

## 2. Camera taxonomy

There are 4 angles (First person, Wide, Orbit, Cinematic), one shot each. See `Docs/CameraTaxonomy.md`.

## 3. Director AI

- **Features (21):** health, low health, enemies alive, nearest enemy distance, enemies in attack range,
  shots / hits taken / kills in a recent window, head angular speed, player speed, time in the current shot,
  the current angle, plus event flags: dead, kill in the last 1.5 s, hit in the last 1 s, wave start in the last 3 s,
  reloading, bullet time.
- **Brain:** utility scoring (`DirectorPolicy.cs`). Each angle gets a score from named, weighted considerations
  (shooting with steady aim → FPV, several enemies / under fire / fast head motion / new wave → Wide,
  downtime / reloading / low health → Orbit, enemy killed / bullet time / death → Cinematic) plus hysteresis and shot fatigue.
  It is deterministic: the same situation always gives the same angle. The bars show a softmax of the scores.
- **Shot grammar:** minimum hold, a challenger must win for 0.6 s before a cut, event cuts, cinematic cooldown,
  blocked-view watchdog, death handling (see the taxonomy doc).
- **Explanations:** every cut stores the considerations that won, e.g.
  `EnemyKilled -> CINE (p=0.97): enemy killed | Action` or `Situation -> WIDE (p=0.71): 4 enemies around, player under fire | Overview`.
- **Baseline:** the white tick is a naive one-rule-per-situation director, for comparison.

The earlier MLP (`Assets/Resources/DirectorAI/director_policy.json`, `Tools/DirectorTraining`) was trained to imitate a
3-angle rule set on synthetic data and is no longer used by the game.

## 4. Live stream website

When the level starts, the game opens **http://localhost:8080** in your browser (Editor/PC).

- Live video of the AI-directed spectator camera (MJPEG, 1280×720 at 30 fps on PC, 960×540 at 20 fps on Quest).
- LIVE badge, current angle (AI / MANUAL), a lower-third with the shot name and the AI's reason, and a flash on every cut.
- Buttons: **AUTO**, **First person**, **Wide**, **Orbit**, **Cinematic**, **👍 Good cut**, **👎 Bad cut**, **Flip**, **Fullscreen**.
  Keys: `0` auto, `1` `2` `3` angles, `=` / `-` rate.
- AI decision bars (model) with white ticks (rule baseline), assessment metrics, game stats, the shot timeline for the last 2 minutes, the decision log, the event feed and the CSV downloads.

**Playing on Quest (build to headset):**
- Same Wi-Fi: open the URL shown on the in-headset panel, for example `http://192.168.0.23:8080`.
- Over USB, which is also "localhost": `adb forward tcp:8080 tcp:8080`, then open http://localhost:8080 on the Mac.
  Use this when campus Wi-Fi blocks device-to-device traffic.

## 5. In-headset AI assessment panel

The panel floats at the lower-left of the player's view. It shows a live preview of what viewers see, the current
angle and shot, the probability bars with rule-baseline ticks, the last decision and its reason, the metrics
(cuts/min, average shot length, confidence, event→cut latency, rule and human agreement, viewer approval,
screen-time split), the event feed, the stream URL and the telemetry folder.
**Toggle:** left thumbstick click on Quest, or **F1**. Spectators never see it.

## 6. VR AI Director app (Windows game library)

VGun can be launched and controlled by the VR AI Director desktop app. The link is
`Assets/Scripts/Broadcast/Integration/VRAIDirectorLink.cs`, adapted from the Game Builder kit's AutoDirector link
(VGun has no AutoDirector package). It only wakes up when the app launches the game (`VRAIDETECTOR_PIPE` is set). Then:

- the game window shows VGun's AI spectator camera instead of the headset mirror, and the app captures and streams it;
- the app's camera lock maps **CloseUp** to first person, **Wide** to wide, **Orbit** to orbit and **Follow** to cinematic.
  A lock holds that exact shot ("Manual camera"), and **Automatic** hands control back to the AI;
- the app's styles set the director's minimum shot length and camera smoothing: Action 1.5 s, Balanced 2.5 s, Calm 4 s;
- the director also runs in the menu, so the app has a picture as soon as the game opens. The browser doesn't open on its own.

Build, test, package and publish on the Windows PC with `Docs/VRAIDirector_Windows_Steps.md`.

## Files

**New**
- `Assets/Scripts/Broadcast/` contains `GameEvents`, `GameStateTracker`, `CameraTaxonomy`, `SpectatorRig`, `DirectorPolicy`,
  `DirectorAI`, `TelemetryRecorder`, `BroadcastServer`, `BroadcastHub`, `SessionController`, `AIPanel` and `BroadcastConfig` (all settings).
- `Assets/Resources/BroadcastWeb/index.html` is the viewer page.
- `Assets/Resources/DirectorAI/director_policy.json` and `training_report.txt` are the old MLP (no longer used).
- `Tools/DirectorTraining/train_director.py` and `analyze_sessions.py`.
- `Docs/` contains this file, `CameraTaxonomy.md` and `VRAIDirector_Windows_Steps.md`.
- `Assets/Scripts/Broadcast/Integration/VRAIDirectorLink.cs` is the VR AI Director app link.

**Changed** (one-line `GameEventBus.Raise(...)` hooks, marked `// telemetry / AI director`)
- `Gun.cs` (shot, reload), `EnemyAi.cs` (spawn, attack, hit, kill), `wave.cs` (wave start/complete), `Target.cs`,
  `BulletTime.cs`, `SpeedUpTime.cs`, `PauseMenu.cs` (pause/resume).
- `XRTarget.cs`: logs player hits and death. Death now runs once and **waits 5 s (`deathCamSeconds`) before returning to the menu**,
  so the death camera can play. The old code started a 5 s wait but loaded the menu immediately.
- `ProjectSettings/TagManager.asset`: layer 14 `SpectatorOnly`, layer 15 `PlayerHUD`.
- `ProjectSettings/ProjectSettings.asset`: Android *Internet Access = Require*, which the server needs on Quest.

## Troubleshooting

- **Stream is upside down:** click **Flip** on the page (remembered), or set `BroadcastConfig.FlipStreamVertically = true`.
- **Black or no video:** check the Console for `[Broadcast]`. As a fallback set `BroadcastConfig.UseAsyncReadback = false`.
- **Port busy:** the server tries ports 8080 to 8089. The actual URL is printed in the Console and shown on the panel.
- **Quest FPS drops:** lower `StreamFps`, `StreamWidth` and `StreamHeight` in `BroadcastConfig`. The spectator camera only renders while someone is watching or the panel is open.
- **Layers missing:** if Unity was open while these files were added, it may have rewritten `TagManager.asset`.
  Add layers `SpectatorOnly` (14) and `PlayerHUD` (15) in *Project Settings → Tags and Layers*. The code falls back to 14 and 15 anyway.
- **Turn everything off:** `BroadcastConfig.Enabled = false`.
