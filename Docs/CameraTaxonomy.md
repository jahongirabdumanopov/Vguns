# VGuns Camera Taxonomy

The AI director makes one decision: **which of four camera angles** the spectators should see.
Each angle has one shot; the spectator rig adapts its framing to the situation. Code:
`Assets/Scripts/Broadcast/CameraTaxonomy.cs`. The same table is written into every telemetry
session as `camera_taxonomy.csv`.

```
CameraAngle (AI decision)          ShotKind
─────────────────────────          ─────────────────
FPV   First person         ──►     FPV_Stabilized
WIDE  Wide                 ──►     WIDE_Overview
ORBIT Orbit                ──►     ORBIT_Player
CINE  Cinematic            ──►     CINE_Action
```

## Shots

| Shot | Angle | Size | Height | Movement | Subject | FOV | Hold (min–max s) | Typical triggers | Purpose |
|---|---|---|---|---|---|---|---|---|---|
| FPV_Stabilized | FPV | Close-up | Eye level | Head-locked | Player view | 80 | 3–14 | Shooting with steady aim, enemy in front | Player's view with head jitter and roll removed |
| WIDE_Overview | WIDE | Wide | High | Crane | Player + enemies within 15 m | 62 | 3–8 | New wave, 3+ enemies, player under fire, fast head motion | High three-quarter shot from behind the player towards the action |
| ORBIT_Player | ORBIT | Medium-wide | Eye level | Orbit | Player stand-in | 58 | 3–9 | Downtime, reloading, low health | Slow orbit around the player |
| CINE_Action | CINE | Medium | Eye level | Dolly | Player + the enemy that just died | 50 | 2.2–3.6 | Enemy killed, multi-kill, bullet time, player death | Short over-the-shoulder push-in on the kill; on death, a crane up and away |

There is no kill cam any more: a kill cuts to **Cinematic** for about 2.5 s, then the director goes back to the game.

## Shot grammar (applies to every decision)

- **Minimum hold** 3 s (or the shot's own minimum), and a new angle must stay the winner for **0.6 s** and beat
  the current one by a clear margin before the cut. This stops ping-ponging between angles.
- **Events** cut straight to their angle after 0.8 s: kill / multi-kill / bullet time → Cinematic, new wave → Wide.
  Being hit is not an event (it fires constantly in a fight); it raises the Wide score instead.
- **Cinematic cooldown** 6 s after a cinematic, so it stays special (a multi-kill skips the cooldown).
- **Shot fatigue**: past a comfortable length (FPV 9 s, Wide 5 s, Orbit 6 s, Cinematic 2.6 s) an angle loses score every second.
- **Blocked view**: if the spectator camera cannot see the player for 0.8 s, the director cuts to first person.
- **Death**: Cinematic crane over the spot where the player fell, held until the level ends.

## Camera placement rules

- The camera never goes below the player's floor (this caused the shots of the underside of the level).
- Wide and Cinematic choose their direction when the shot starts and only drift slowly, so they don't swing when the player turns their head.
- Wide searches around its preferred direction for a spot with a clear line of sight; Cinematic picks the side of the action it can see from.
- Walls between the player and the camera pull the camera in front of them.
- Enemy health labels are turned towards the spectator camera while it renders, so they are never mirrored.

## Player stand-in

VR has no visible player body, so wide, orbit and cinematic shots would show floating hands.
The rig spawns a simple capsule body + head with a visor on the `SpectatorOnly` layer. Only the
spectator camera renders it; the headset camera ignores that layer. The in-headset AI panel is on
the `PlayerHUD` layer, which the spectator camera ignores.
