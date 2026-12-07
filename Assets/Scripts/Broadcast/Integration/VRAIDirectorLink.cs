using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;
using VGuns.Broadcast;

namespace Capstone.AutoDirector
{
    /// <summary>
    /// Connects VGun's AI camera director to the VR AI Director desktop app. It only runs when the app launched
    /// the game (the app sets VRAIDETECTOR_PIPE, VRAIDETECTOR_TOKEN and VRAIDETECTOR_ADAPTER); otherwise the game
    /// is untouched.
    ///
    /// Adapted for VGun from the AutoDirector link in the VR AI Director Game Builder kit. VGun has no
    /// AutoDirector package; it has its own director (VGuns.Broadcast: DirectorAI + SpectatorRig). The pipe
    /// protocol, messages and telemetry fields are unchanged. What changed:
    ///  - AutoDirectorController / CameraRig / ProgramOutput / SwitchController are replaced by VGun's
    ///    SessionController, DirectorAI and SpectatorRig (found through BroadcastHub, per scene).
    ///  - The app's four cameras map onto VGun's shot taxonomy:
    ///       CloseUp -> FPV_Stabilized (first person)
    ///       Wide    -> WIDE_Overview
    ///       Orbit   -> ORBIT_Player
    ///       Follow  -> CINE_Action (cinematic)
    ///  - Styles / timing set DirectorAI.MinHold and SpectatorRig.SmoothingScale.
    ///  - The program camera is drawn full-window on display 0 (the headset mirror is turned off), since
    ///    there is no ProgramOutput component. Unity 2020.3 has no FindFirstObjectByType, so none is used.
    /// </summary>
    public sealed class VRAIDirectorLink : MonoBehaviour
    {
        /// <summary>The four cameras of the VR AI Director app (same names as AutoDirector's ShotKind).</summary>
        private enum AppShot { Wide, Follow, Orbit, CloseUp }

        [Serializable] private sealed class Envelope { public string type; public string token; public string kind; public string value; public float number; }
        [Serializable] private sealed class Ack { public string type = "hello_ack"; public bool accepted; }
        [Serializable] private sealed class TelemetryEnvelope { public string type = "telemetry"; public TelemetryData data; }
        [Serializable]
        private sealed class TelemetryData
        {
            public bool Connected;
            public bool Ready;
            public string Scene;
            public string Shot;
            public string Style;
            public long FrameId;
            public double ProgramFps;
            public int Width;
            public int Height;
            public string Warning;
            public string ProgramWindowTitle;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Bootstrap()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VRAIDETECTOR_PIPE"))) return;
            var host = new GameObject("VRAIDirectorLink");
            DontDestroyOnLoad(host);
            host.AddComponent<VRAIDirectorLink>();
        }

        private readonly object _telemetryGate = new object();
        private readonly object _commandGate = new object();
        private readonly Queue<string> _commands = new Queue<string>();
        private string _telemetryJson;
        private string _pipeName, _token;
        private Thread _pipeThread;
        private NamedPipeServerStream _server;
        private volatile bool _stopping;
        private volatile bool _connected;
        private string _style = "Balanced";
        private float _minShotSeconds = 2.5f;
        private float _smoothingSeconds = 0.6f;
        private long _frameId;
        private float _fps;
        private float _nextTelemetry;
        private bool _timingSet;
        private SessionController _lastSession;

        // Program output on the game window
        private Camera _windowClearCamera;
        private Texture2D _black;
        private bool _mirrorDisabled;
        private UnityEngine.XR.GameViewRenderMode _originalMirrorMode;

        private void Awake()
        {
            _pipeName = Environment.GetEnvironmentVariable("VRAIDETECTOR_PIPE");
            _token = Environment.GetEnvironmentVariable("VRAIDETECTOR_TOKEN");
            if (string.IsNullOrEmpty(_pipeName) || _token == null || _token.Length != 64) { enabled = false; return; }
            // The app captures the game window, so the program image must not wait for the window to be in front.
            Application.runInBackground = true;
            _originalMirrorMode = UnityEngine.XR.XRSettings.gameViewRenderMode;
            _black = new Texture2D(1, 1);
            _black.SetPixel(0, 0, Color.black);
            _black.Apply();
            CreateWindowCamera();
            _pipeThread = new Thread(PipeLoop) { IsBackground = true, Name = "VR AI Director link" };
            _pipeThread.Start();
        }

        /// <summary>A desktop-only camera that just clears the game window, so it is presented even with the mirror off.</summary>
        private void CreateWindowCamera()
        {
            var go = new GameObject("VRAIDirector Window Camera");
            go.transform.SetParent(transform, false);
            _windowClearCamera = go.AddComponent<Camera>();
            _windowClearCamera.stereoTargetEye = StereoTargetEyeMask.None;   // desktop window only, never the headset
            _windowClearCamera.targetDisplay = 0;
            _windowClearCamera.clearFlags = CameraClearFlags.SolidColor;
            _windowClearCamera.backgroundColor = Color.black;
            _windowClearCamera.cullingMask = 0;
            _windowClearCamera.depth = 100;
            _windowClearCamera.enabled = false;
        }

        // ------------------------------------------------------------------
        // VGun director access
        // ------------------------------------------------------------------
        private static SessionController Session
        {
            get { return BroadcastHub.Instance != null ? BroadcastHub.Instance.Session : null; }
        }

        private static DirectorAI Director
        {
            get { var s = Session; return s != null ? s.Director : null; }
        }

        private static SpectatorRig Rig
        {
            get { var s = Session; return s != null ? s.Rig : null; }
        }

        /// <summary>The director has a live session with a program texture and has made its first decision.</summary>
        private static bool Running
        {
            get
            {
                var d = Director; var r = Rig;
                return d != null && d.isActiveAndEnabled && d.Metrics != null && d.Metrics.Ticks > 0
                       && r != null && r.Target != null;
            }
        }

        private static AppShot ToAppShot(ShotKind shot)
        {
            switch (shot)
            {
                case ShotKind.FPV_Stabilized: return AppShot.CloseUp;
                case ShotKind.WIDE_Overview: return AppShot.Wide;
                case ShotKind.ORBIT_Player: return AppShot.Orbit;
                default: return AppShot.Follow;   // CINE_Action
            }
        }

        private static ShotKind FromAppShot(AppShot shot)
        {
            switch (shot)
            {
                case AppShot.CloseUp: return ShotKind.FPV_Stabilized;
                case AppShot.Follow: return ShotKind.CINE_Action;
                case AppShot.Wide: return ShotKind.WIDE_Overview;
                default: return ShotKind.ORBIT_Player;
            }
        }

        // ------------------------------------------------------------------
        private void Update()
        {
            _frameId++;
            _fps = Mathf.Lerp(_fps, 1f / Mathf.Max(Time.unscaledDeltaTime, 1e-4f), 0.1f);
            ApplyCommands();

            // Each level load starts a new VGun session: carry the app's style/timing over to it.
            var session = Session;
            if (session != _lastSession)
            {
                _lastSession = session;
                if (_timingSet && session != null) SetTiming(_minShotSeconds, _smoothingSeconds);
            }

            var running = Running;
            var rig = Rig;
            UpdateWindowOutput(running, rig);

            if (Time.unscaledTime < _nextTelemetry) return;
            _nextTelemetry = Time.unscaledTime + 0.125f;
            var director = Director;
            float programHz = BroadcastConfig.StreamFps;
            var data = new TelemetryData
            {
                Connected = _connected,
                Ready = running,
                Scene = SceneManager.GetActiveScene().name,
                Shot = running ? ToAppShot(rig.Shot).ToString() : "",
                Style = _style,
                FrameId = _frameId,
                // The program camera renders at most programHz, and never faster than the game itself.
                ProgramFps = running ? Math.Round(programHz > 0f ? Mathf.Min(_fps, programHz) : _fps, 1) : 0,
                Width = rig != null && rig.Target != null ? rig.Target.width : 0,
                Height = rig != null && rig.Target != null ? rig.Target.height : 0,
                Warning = Session == null ? "VGun director is not in this scene" : !running ? "VGun director is starting" :
                    director.HasOverride ? "Manual camera" : "",
                ProgramWindowTitle = Application.productName,
            };
            var json = JsonUtility.ToJson(new TelemetryEnvelope { data = data });
            lock (_telemetryGate) _telemetryJson = json;
        }

        /// <summary>Show the program camera in the game window instead of the headset mirror.</summary>
        private void UpdateWindowOutput(bool running, SpectatorRig rig)
        {
            bool show = running && rig != null && rig.Target != null;
            if (rig != null) rig.ForceRender = rig.ForceRender || show;   // render at stream rate even with no web viewers
            if (show && !_mirrorDisabled)
            {
                UnityEngine.XR.XRSettings.gameViewRenderMode = UnityEngine.XR.GameViewRenderMode.None;
                _mirrorDisabled = true;
            }
            else if (!show && _mirrorDisabled)
            {
                UnityEngine.XR.XRSettings.gameViewRenderMode = _originalMirrorMode;
                _mirrorDisabled = false;
            }
            if (_windowClearCamera != null) _windowClearCamera.enabled = show;
        }

        private void OnGUI()
        {
            if (Event.current.type != EventType.Repaint || !_mirrorDisabled) return;
            var rig = Rig;
            if (rig == null || rig.Target == null) return;
            GUI.depth = -1000;
            var screen = new Rect(0, 0, Screen.width, Screen.height);
            GUI.DrawTexture(screen, _black, ScaleMode.StretchToFill, false);
            GUI.DrawTexture(screen, rig.Target, ScaleMode.ScaleToFit, false);
        }

        private void ApplyCommands()
        {
            while (true)
            {
                string line;
                lock (_commandGate) { if (_commands.Count == 0) return; line = _commands.Dequeue(); }
                Envelope command;
                try { command = JsonUtility.FromJson<Envelope>(line); }
                catch (Exception) { continue; }
                if (command == null || command.type != "command" || !Running) continue;
                var director = Director;
                switch (command.kind)
                {
                    case "LockShot":
                        AppShot shot;
                        if (Enum.TryParse(command.value, false, out shot) && Enum.IsDefined(typeof(AppShot), shot))
                            director.ForceShot(FromAppShot(shot));
                        break;
                    case "SafeView": director.ForceShot(FromAppShot(AppShot.Wide)); break;
                    case "Automatic": director.SetOverride(null); break;
                    case "SetStyle":
                        // Styles map to the director's anti-flicker timing: calmer styles hold shots longer.
                        if (command.value == "Action") { _style = "Action"; SetTiming(1.5f, 0.35f); }
                        else if (command.value == "Calm") { _style = "Calm"; SetTiming(4f, 1f); }
                        else if (command.value == "Balanced") { _style = "Balanced"; SetTiming(2.5f, 0.6f); }
                        break;
                    case "SetSmoothing":
                        if (command.number >= 0f && command.number <= 10f) SetTiming(_minShotSeconds, command.number);
                        break;
                    case "SetMinimumShotSeconds":
                        if (command.number >= 0.5f && command.number <= 30f) SetTiming(command.number, _smoothingSeconds);
                        break;
                }
            }
        }

        private void SetTiming(float minShot, float smoothing)
        {
            _timingSet = true;
            _minShotSeconds = Mathf.Clamp(minShot, 0.5f, 30f);
            _smoothingSeconds = Mathf.Clamp(smoothing, 0f, 10f);
            var director = Director;
            if (director != null)
            {
                director.MinHold = _minShotSeconds;
                // Important events may still cut sooner, but never sooner than the user's minimum allows.
                director.EventMinHold = Mathf.Min(director.EventMinHold, _minShotSeconds);
            }
            var rig = Rig;
            if (rig != null) rig.SmoothingScale = _smoothingSeconds / 0.6f;   // 0.6 s = VGun's normal smoothing
        }

        // ------------------------------------------------------------------
        // Pipe: unchanged from the Game Builder kit
        // ------------------------------------------------------------------
        private void PipeLoop()
        {
            while (!_stopping)
            {
                try
                {
                    using (var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None))
                    {
                        _server = server;
                        server.WaitForConnection();
                        using (var reader = new StreamReader(server, new UTF8Encoding(false), false, 1024, true))
                        using (var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, true) { AutoFlush = true })
                        {
                            var hello = JsonUtility.FromJson<Envelope>(ReadLine(reader) ?? "{}");
                            var accepted = hello != null && hello.type == "hello" && SameToken(hello.token, _token);
                            writer.WriteLine(JsonUtility.ToJson(new Ack { accepted = accepted }));
                            if (!accepted) continue;
                            _connected = true;
                            var commandThread = new Thread(() => ReadCommands(reader, server)) { IsBackground = true, Name = "VR AI Director commands" };
                            commandThread.Start();
                            string last = null;
                            while (!_stopping && server.IsConnected)
                            {
                                string telemetry;
                                lock (_telemetryGate) telemetry = _telemetryJson;
                                if (telemetry != null && telemetry != last) { writer.WriteLine(telemetry); last = telemetry; }
                                Thread.Sleep(100);
                            }
                            commandThread.Join(1000);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!_stopping) Debug.LogWarning("[VGun] VR AI Director link reconnecting after " + ex.GetType().Name);
                    Thread.Sleep(200);
                }
                finally { _connected = false; _server = null; }
            }
        }

        private void ReadCommands(StreamReader reader, NamedPipeServerStream server)
        {
            try
            {
                while (!_stopping && server.IsConnected)
                {
                    var line = ReadLine(reader);
                    if (line == null) break;
                    lock (_commandGate) { if (_commands.Count < 32) _commands.Enqueue(line); }
                }
            }
            catch (Exception) { }
            finally { try { server.Dispose(); } catch (ObjectDisposedException) { } }
        }

        private static string ReadLine(TextReader reader)
        {
            var line = new StringBuilder();
            while (true)
            {
                var value = reader.Read();
                if (value < 0)
                {
                    if (line.Length == 0) return null;
                    throw new InvalidDataException("Partial message");
                }
                if (value == '\n') return line.ToString().TrimEnd('\r');
                if (line.Length >= 4096) throw new InvalidDataException("Message too long");
                line.Append((char)value);
            }
        }

        private static bool SameToken(string a, string b)
        {
            if (a == null || b == null) return false;
            var difference = a.Length ^ b.Length;
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++) difference |= a[i] ^ b[i];
            return difference == 0;
        }

        private void OnDestroy()
        {
            _stopping = true;
            if (_mirrorDisabled) UnityEngine.XR.XRSettings.gameViewRenderMode = _originalMirrorMode;
            try { if (_server != null) _server.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
