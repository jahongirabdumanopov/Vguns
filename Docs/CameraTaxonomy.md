# VGuns Camera Taxonomy

The AI director makes one decision: **which of three camera angles** the spectators should see.
Each angle has one shot; the spectator rig adapts its framing to the situation. Code:
`Assets/Scripts/Broadcast/CameraTaxonomy.cs`. The same table is written into every telemetry
session as `camera_taxonomy.csv`.

```
CameraAngle (AI decision)          ShotKind
─────────────────────────          ─────────────────
FPV   First person         ──►     FPV_Stabilized
WIDE  Wide                 ──►     WIDE_Overview
ORBIT Orbit                ──►     ORBIT_Player
```

## Shots

| Shot | Angle | Size | Height | Movement | Subject | FOV | Hold (min–max s) | Typical triggers | Purpose |
|---|---|---|---|---|---|---|---|---|---|
| FPV_Stabilized | FPV | Close-up | Eye level | Head-locked | Player view | 80 | 3–14 | Shooting with steady aim, enemy in front | Player's view with head jitter and roll removed |
| WIDE_Overview | WIDE | Wide | High | Crane | Player + enemies within 15 m | 62 | 3–8 | New wave, 3+ enemies, player under fire, fast head motion, player death | High three-quarter shot from behind the player towards the action |
| ORBIT_Player | ORBIT | Medium-wide | Eye level | Orbit | Player stand-in | 58 | 3–9 | Downtime, reloading, low health | Slow orbit around the player |

There is no kill cam and no Cinematic camera any more (it ended up pointing at the floor and the player's legs). A kill raises the First person score, so viewers see the kill through the player's eyes.

## Shot grammar (applies to every decision)

- **Minimum hold** 3 s (or the shot's own minimum), and a new angle must stay the winner for **0.6 s** and beat
  the current one by a clear margin before the cut. This stops ping-ponging between angles.
- **Events**: a new wave cuts straight to Wide after 0.8 s. Being hit is not an event (it fires constantly in a fight); it raises the Wide score instead.
- **Shot fatigue**: past a comfortable length (FPV 9 s, Wide 5 s, Orbit 6 s) an angle loses score every second.
- **Blocked view**: if the spectator camera cannot see the player, or a wall/overhang squeezes it so close it would only show floor, for 0.8 s, the director cuts to first person.
- **Death**: Wide over the spot where the player fell, held until the level ends.

## Camera placement rules

- The camera never goes below the player's floor (this caused the shots of the underside of the level).
- Wide chooses its direction when the shot starts and only drift slowly, so they don't swing when the player turns their head.
- Wide searches around its preferred direction for a spot with a clear line of sight.
- Walls between the player and the camera pull the camera in front of them.
- Enemy health labels are turned towards the spectator camera while it renders, so they are never mirrored.

## Player stand-in

VR has no visible player body, so wide and orbit shots would show floating hands.
The rig spawns a simple capsule body + head with a visor on the `SpectatorOnly` layer. Only the
spectator camera renders it; the headset camera ignores that layer. The in-headset AI panel is on
the `PlayerHUD` layer, which the spectator camera ignores.
