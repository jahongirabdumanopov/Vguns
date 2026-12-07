# VGun → VR AI Director: prompt for the Windows game PC

Paste everything below the line into the Claude Code session on the Windows game PC.
Before that, push the VGuns project from the Mac (`git push origin master`) so the PC can pull it.

---

You are working on the Unity project for **VGun** on this Windows PC. Your goal: make VGun a working entry in the **VR AI Director** desktop app's Game Library. When VR AI Director launches it, the app should control VGun's camera director and stream its program camera.

**VGun is different from the other games:** it does **not** use the AutoDirector package (`com.capstone.autodirector`). It has its own AI camera director (`Assets/Scripts/Broadcast/`, namespace `VGuns.Broadcast`), and the VR AI Director link has **already been adapted** to it: `Assets/Scripts/Broadcast/Integration/VRAIDirectorLink.cs` (class `Capstone.AutoDirector.VRAIDirectorLink`, same pipe protocol). **Do not copy the kit's `AutoDirector-link/VRAIDirectorLink.cs` into this project.** It would not compile (there is no AutoDirector package, and it uses `FindFirstObjectByType`, which Unity 2020.3 doesn't have), and two classes with the same name would clash.

How the app's cameras map onto VGun's shots: **CloseUp** = first person, **Wide** = wide, **Orbit** = orbit, **Follow** = cinematic.

Use the command line where you can. Use computer use when a step only works in a GUI: the Unity Editor, the VR AI Director app, or a sign-in page. Other Claude sessions on this PC may be doing the same for other games and share this screen. Before any computer-use step, make sure no other session is using the screen; if one is, wait. Never type passwords, tokens or stream keys yourself: when a sign-in is needed, ask me to do it and wait.

### Game details

- Title: **VGun**
- Library id: `vgun`
- Project: `https://github.com/jahongirabdumanopov/Vguns` (clone it, or `git pull` if it's already here)
- Unity version: **2020.3.39f1** with **Windows Build Support (Mono)**. If either is missing, ask me before installing.
- Licence: **MIT** (`LICENSE` in the project root, "Copyright (c) 2021 Brett Davis"). It is based on `https://github.com/Jetss3/VGuns-Unity-VR`, so use `--license MIT --source https://github.com/Jetss3/VGuns-Unity-VR`. Confirm the LICENSE file is still MIT before publishing; if not, stop before step 6 and ask me.

### 1. Get the tools

1. Download `https://download.vr-ai-director.workers.dev/downloads/VR-AI-Director-GameBuilder-win-x64.zip` into a new empty folder such as `C:\VRAID\tools` and unzip it. You only need `vraid-gamebuilder.exe` from it for VGun.
2. Make sure VR AI Director **0.3.1 or newer** is installed. If it isn't, install it from `https://download.vr-ai-director.workers.dev`. Windows SmartScreen may warn because it's an unsigned testing build; ask me to click "More info → Run anyway".
3. Run `vraid-gamebuilder.exe doctor` and report anything it lists as missing.

### 2. Check the link is in the project

1. Confirm `Assets/Scripts/Broadcast/Integration/VRAIDirectorLink.cs` exists. Don't edit scenes.
2. Open the project in Unity 2020.3.39f1 (or run it in batch mode) and confirm the scripts compile without errors.

### 3. Build for Windows PC VR

1. **Project Settings → XR Plug-in Management → Windows / Standalone** should already have **OpenXR** enabled, with the **Oculus Touch Controller Profile** under **OpenXR → Interaction Profiles**. Check it; only change it if it's missing. Leave the Android settings as they are.
2. Build with **File → Build Settings → Windows, Architecture x86_64**, using the scenes already in Build Settings (Menu, Endless Level), into the empty folder `C:\VRAID\builds\VGun`:
   `"C:\Program Files\Unity\Hub\Editor\2020.3.39f1\Editor\Unity.exe" -batchmode -quit -projectPath "<project>" -buildTarget Win64 -buildWindows64Player "C:\VRAID\builds\VGun\VGun.exe" -logFile C:\VRAID\builds\vgun-build.log`
   If the build fails, read the log, fix the cause and build again. Tell me before changing anything outside `Assets/Scripts/Broadcast/`.
3. Start the built game once on its own. With the headset on Link it should show the VR view as usual, starting in the menu. VGun also opens a small web viewer server on port 8080; if Windows Firewall asks, ask me to choose.

### 4. Test the link before packaging

VGun starts in its menu. When VR AI Director launches it, the director already runs in the menu, so this test doesn't need anyone to start the level. Run this in PowerShell with the headset on Link. It should print a `hello_ack` with `"accepted":true`, then telemetry lines with `"Ready":true` and a `"Shot"` of Wide, Follow, Orbit or CloseUp.

```
$exe   = "C:\VRAID\builds\VGun\VGun.exe"
$pipe  = "vraid-test-" + [guid]::NewGuid().ToString("N")
$token = -join ((1..64) | ForEach-Object { '{0:x}' -f (Get-Random -Maximum 16) })
$env:VRAIDETECTOR_PIPE = $pipe; $env:VRAIDETECTOR_TOKEN = $token; $env:VRAIDETECTOR_ADAPTER = "vgun"
$game = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru
$client = New-Object System.IO.Pipes.NamedPipeClientStream(".", $pipe, [System.IO.Pipes.PipeDirection]::InOut)
$client.Connect(60000)
$writer = New-Object System.IO.StreamWriter($client); $writer.AutoFlush = $true
$reader = New-Object System.IO.StreamReader($client)
$writer.WriteLine((@{ type = "hello"; token = $token } | ConvertTo-Json -Compress))
$reader.ReadLine()                                   # expect {"type":"hello_ack","accepted":true}
1..5 | ForEach-Object { $reader.ReadLine() }        # telemetry
$writer.WriteLine('{"type":"command","kind":"LockShot","value":"Orbit"}')
$deadline = (Get-Date).AddSeconds(10)
do { $line = $reader.ReadLine() } until ($line -match '"Shot":"Orbit"' -or (Get-Date) -gt $deadline)
$line                                                # expect "Shot":"Orbit" and "Warning":"Manual camera"
$writer.WriteLine('{"type":"command","kind":"Automatic"}')
$client.Dispose(); Stop-Process -Id $game.Id
```

While it runs, the game's desktop window should show VGun's AI spectator camera (first person, wide, orbit or cinematic, with a teal stand-in body for the player), not the headset mirror. Take a screenshot to confirm. If the first telemetry lines say `"Ready":false` with `"Warning":"VGun director is starting"`, read a few more lines; it becomes ready after the first director decision (under a second). If the pipe never connects or the window shows the headset mirror, report the error and the game's `Player.log` (`%USERPROFILE%\AppData\LocalLow\Metis Studio's\Virtual Guns\Player.log`, lines with `[VGun]`, `[Broadcast]`, `[DirectorAI]` or exceptions).

### 5. Package

```
C:\VRAID\tools\VR-AI-Director-GameBuilder-win-x64\vraid-gamebuilder.exe package "C:\VRAID\builds\VGun" --title "VGun" --id vgun --license MIT --source https://github.com/Jetss3/VGuns-Unity-VR --out "C:\VRAID\packages\vgun"
```

It stops if the build isn't 64-bit Windows, is missing the link, or has no Unity player. Fix whatever it reports.

### 6. Publish (ask me first)

Publishing uploads the build as a **public** GitHub release in `VR-AI-Director-hub/vr-ai-director-builds`.

1. Show me the package summary: size, licence and source, plus the licence you found in `LICENSE`.
2. Wait for my "yes".
3. Check `gh auth status`. If it isn't signed in to an account that can write to that repository, ask me to run `gh auth login` and wait.
4. Run `vraid-gamebuilder.exe publish "C:\VRAID\packages\vgun"`

### 7. Add it to the app and check streaming (computer use)

1. Open VR AI Director. Go to **Settings → Developer access**. Ask me to type the developer username and password myself, and wait.
2. Choose **Import manifest**, pick `C:\VRAID\packages\vgun\manifest.json` and confirm. The game appears in the **Game library** as Unverified.
3. In the Game library, select **VGun**, then choose **Download and prepare** and confirm the **Install test build** dialog. Once it's ready, choose **Launch**.
4. Check that the app connects. **Studio** should show VGun's program camera in the preview, and the **AI director** page should show the live camera changing. Locking Wide / Follow / Orbit / CloseUp there should switch the game's camera, and **Return to automatic** should hand control back.
5. Don't go live on YouTube and don't mark the game Supported. I'll do both after testing with the headset.

### Report back

Tell me:

- what you changed in the project (ideally nothing);
- the build folder and its size;
- the results of the step 4 pipe test (paste the ack line and two telemetry lines);
- whether it was published and imported;
- what you saw in the app in step 7;
- anything that didn't work, with the error text.

Say clearly which checks you actually ran and which you couldn't.
