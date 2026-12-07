using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace VGuns.Broadcast
{
    /// <summary>
    /// The broadcast (spectator) camera. It is separate from the headset camera,
    /// renders into a RenderTexture, frames the shot the director picks, and
    /// hands JPEG frames to the web stream.
    /// Also spawns a simple stand-in body for the player that only the spectator
    /// camera can see (so third-person and cinematic shots show where the player is).
    /// </summary>
    public class SpectatorRig : MonoBehaviour
    {
        public Camera Cam { get; private set; }
        public RenderTexture Target { get; private set; }
        public ShotKind Shot { get; private set; }
        public CameraAngle Angle { get { return CameraTaxonomy.AngleOf(Shot); } }
        public float ShotStartTime { get; private set; }
        public float MeasuredStreamFps { get; private set; }

        /// <summary>Render even with no stream viewers (e.g. the in-headset panel preview is visible).</summary>
        public bool ForceRender;

        /// <summary>Scales camera smoothing: 1 = default, &lt;1 snappier, &gt;1 floatier (set by the VR AI Director app styles).</summary>
        public float SmoothingScale = 1f;

        GameStateTracker state;
        BroadcastServer server;
        int spectatorOnlyLayer, hudLayer;
        int envMask;

        GameObject mannequin;
        Transform body, headBall;

        // Shot context
        float orbitAngle;
        Vector3 deathStartPos;
        Quaternion deathStartRot;
        Vector3 velocity;
        bool snapNext;
        float shotYaw;           // base direction of the current shot, locked at the cut (no swinging with head turns)
        float yawOffset;         // offset found by the clear-view search
        float sideSign = 1f;     // cinematic: which side of the action line
        Vector3 cineTarget;      // cinematic: what the player is looking at (the enemy that died)
        float floorY;
        float blockedTime;

        /// <summary>How long the spectator camera has not been able to see the player.</summary>
        public float BlockedSeconds { get { return blockedTime; } }

        static readonly float[] SearchOffsets = { 0f, 30f, -30f, 60f, -60f, 95f, -95f, 135f, -135f, 180f };

        // Capture
        float nextRender;
        bool readbackPending;
        readonly Stack<byte[]> bufferPool = new Stack<byte[]>();
        readonly object poolLock = new object();
        int encodedFrames;
        float fpsWindowStart;

        public void Init(GameStateTracker tracker, BroadcastServer srv)
        {
            state = tracker;
            server = srv;

            spectatorOnlyLayer = BroadcastConfig.LayerOrDefault(BroadcastConfig.SpectatorOnlyLayerName, 14);
            hudLayer = BroadcastConfig.LayerOrDefault(BroadcastConfig.PlayerHudLayerName, 15);

            // Collision mask for camera placement: world geometry only.
            int ignore = (1 << spectatorOnlyLayer) | (1 << hudLayer);
            foreach (var n in new[] { "Ignore Raycast", "UI", "Interactable", "XR Rig", "Enemy", "Player", "Bullets", "Menu" })
            {
                int l = LayerMask.NameToLayer(n);
                if (l >= 0) ignore |= 1 << l;
            }
            envMask = ~ignore;

            // Headset camera must not see the stand-in body.
            if (state.HeadCamera != null) state.HeadCamera.cullingMask &= ~(1 << spectatorOnlyLayer);

            Target = new RenderTexture(BroadcastConfig.StreamWidth, BroadcastConfig.StreamHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Target.name = "SpectatorRT";
            Target.antiAliasing = BroadcastConfig.StreamAntiAliasing;
            Target.Create();

            var camGo = new GameObject("Spectator Camera (AI Director)");
            camGo.transform.SetParent(transform, false);
            Cam = camGo.AddComponent<Camera>();
            Cam.enabled = false;                         // rendered manually at stream fps
            Cam.stereoTargetEye = StereoTargetEyeMask.None;
            Cam.targetTexture = Target;
            Cam.nearClipPlane = 0.1f;
            Cam.farClipPlane = 300f;
            Cam.depth = -50;
            if (state.HeadCamera != null)
            {
                Cam.clearFlags = state.HeadCamera.clearFlags;
                Cam.backgroundColor = state.HeadCamera.backgroundColor;
                Cam.cullingMask = state.HeadCamera.cullingMask | (1 << spectatorOnlyLayer);
            }
            Cam.cullingMask &= ~(1 << hudLayer);

            BuildMannequin();

            if (state.Head != null)
            {
                Cam.transform.SetPositionAndRotation(state.Head.position, state.Head.rotation);
            }
            SetShot(ShotKind.FPV_Stabilized);
            fpsWindowStart = Time.realtimeSinceStartup;
        }

        void BuildMannequin()
        {
            mannequin = new GameObject("Player Stand-in (spectator only)");
            mannequin.transform.SetParent(transform, false);

            var color = new Color(0.1f, 0.75f, 0.85f);

            var b = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            b.name = "Body";
            Destroy(b.GetComponent<Collider>());
            b.transform.SetParent(mannequin.transform, false);
            b.transform.localScale = new Vector3(0.42f, 0.55f, 0.32f);
            body = b.transform;

            var hball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            hball.name = "Head";
            Destroy(hball.GetComponent<Collider>());
            hball.transform.SetParent(mannequin.transform, false);
            hball.transform.localScale = Vector3.one * 0.24f;
            headBall = hball.transform;

            var visor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            visor.name = "Visor";
            Destroy(visor.GetComponent<Collider>());
            visor.transform.SetParent(headBall, false);
            visor.transform.localPosition = new Vector3(0f, 0.05f, 0.42f);
            visor.transform.localScale = new Vector3(0.85f, 0.35f, 0.3f);

            foreach (var r in mannequin.GetComponentsInChildren<Renderer>())
            {
                r.material.color = r.gameObject.name == "Visor" ? new Color(0.05f, 0.05f, 0.08f) : color;
                r.shadowCastingMode = ShadowCastingMode.On;
            }
            SetLayerRecursive(mannequin, spectatorOnlyLayer);
        }

        static void SetLayerRecursive(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform t in go.transform) SetLayerRecursive(t.gameObject, layer);
        }

        // ------------------------------------------------------------------
        // Shot control
        // ------------------------------------------------------------------
        public void SetShot(ShotKind shot)
        {
            Shot = shot;
            ShotStartTime = GameEventBus.Now;
            snapNext = true;
            velocity = Vector3.zero;
            blockedTime = 0f;
            yawOffset = 0f;
            var spec = CameraTaxonomy.Get(shot);
            if (Cam != null)
            {
                Cam.fieldOfView = spec.FieldOfView;
                deathStartPos = Cam.transform.position;
                deathStartRot = Cam.transform.rotation;
            }
            if (state == null || state.Head == null) return;

            Vector3 head = state.Head.position;
            UpdateFloor(head);
            Vector3 fwd = state.FlatForward;
            shotYaw = Yaw(fwd);
            Vector3 toCam = Cam != null ? Cam.transform.position - head : -fwd;
            orbitAngle = Yaw(toCam);

            switch (shot)
            {
                case ShotKind.WIDE_Overview:
                {
                    Vector3 c = ActionCenter(head);
                    Vector3 d = c - head; d.y = 0f;
                    shotYaw = Yaw(d.sqrMagnitude > 1f ? d : fwd);
                    yawOffset = FindClearOffset(c, head, shotYaw, WideDistance(head, c), true);
                    break;
                }
                case ShotKind.ORBIT_Player:
                {
                    // start behind the player's shoulder and swing round
                    orbitAngle = Yaw(-fwd) + 35f;
                    break;
                }
                case ShotKind.CINE_Action:
                {
                    if (state.IsDead)
                    {
                        deathStartPos = head;
                        deathStartRot = state.Head.rotation;
                        break;
                    }
                    bool recentKill = GameEventBus.Now - state.LastKillTime < 3f;
                    if (recentKill) cineTarget = state.LastKillPosition + Vector3.up * 0.9f;
                    else if (state.NearestEnemy != null) cineTarget = state.NearestEnemy.transform.position + Vector3.up * 0.9f;
                    else cineTarget = head + fwd * 6f;
                    Vector3 d = cineTarget - head; d.y = 0f;
                    shotYaw = Yaw(d.sqrMagnitude > 0.25f ? d : fwd);
                    // pick the side of the action line the camera can see from
                    sideSign = 1f;
                    Vector3 a = CinePosition(head, 1f, 0f), b = CinePosition(head, -1f, 0f);
                    bool okA = GoodSpot(a, head), okB = GoodSpot(b, head);
                    if (!okA && okB) sideSign = -1f;
                    else if (okA == okB && Vector3.Distance(deathStartPos, b) > Vector3.Distance(deathStartPos, a)) sideSign = -1f;  // the bigger visual change reads as a deliberate cut
                    break;
                }
            }
        }

        static float Yaw(Vector3 v) { return Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg; }
        static Vector3 Dir(float yaw) { return Quaternion.Euler(0f, yaw, 0f) * Vector3.forward; }

        void UpdateFloor(Vector3 head)
        {
            RaycastHit hit;
            if (Physics.Raycast(head, Vector3.down, out hit, 4f, envMask, QueryTriggerInteraction.Ignore))
                floorY = hit.point.y;
            else
                floorY = head.y - 1.7f;
        }

        /// <summary>Player plus the enemies close enough to matter (player weighted double).</summary>
        Vector3 ActionCenter(Vector3 head)
        {
            Vector3 c = head * 2f; float n = 2f;
            foreach (var e in state.Enemies)
            {
                if (e == null) continue;
                Vector3 ep = e.transform.position;
                if ((ep - head).sqrMagnitude > 15f * 15f) continue;
                c += ep; n += 1f;
            }
            c /= n;
            c.y = Mathf.Max(c.y, floorY + 1f);
            return c;
        }

        float WideDistance(Vector3 head, Vector3 c)
        {
            float spread = Vector3.Distance(c, head);
            foreach (var e in state.Enemies)
            {
                if (e == null) continue;
                float d = Vector3.Distance(c, e.transform.position);
                if (d < 15f) spread = Mathf.Max(spread, d);
            }
            return Mathf.Clamp(spread * 1.3f + 4.5f, 6f, 13f);
        }

        Vector3 CinePosition(Vector3 head, float side, float progress)
        {
            Vector3 axis = Dir(shotYaw);
            Vector3 right = Vector3.Cross(Vector3.up, axis);
            float back = Mathf.Lerp(2.3f, 1.7f, progress);       // slow push-in
            float sideAmt = Mathf.Lerp(1.5f, 1.1f, progress);
            return head - axis * back + right * (sideAmt * side) - Vector3.up * 0.2f;
        }

        /// <summary>Camera spot is outside geometry, above the player's floor and can see the subject.</summary>
        bool GoodSpot(Vector3 pos, Vector3 subject)
        {
            if (pos.y < floorY + 0.4f) return false;
            if (Physics.CheckSphere(pos, 0.2f, envMask, QueryTriggerInteraction.Ignore)) return false;
            return CanSee(pos, subject);
        }

        bool CanSee(Vector3 from, Vector3 subject)
        {
            Vector3 d = subject - from;
            float len = d.magnitude;
            if (len < 0.05f) return true;
            RaycastHit hit;
            if (!Physics.Raycast(from, d / len, out hit, len, envMask, QueryTriggerInteraction.Ignore)) return true;
            return hit.distance > len - 0.5f;   // hit right at the subject (its own collider) is fine
        }

        /// <summary>Search around the preferred direction for a spot with a clear view of the subject.</summary>
        float FindClearOffset(Vector3 pivot, Vector3 subject, float yaw, float dist, bool high)
        {
            foreach (float off in SearchOffsets)
            {
                Vector3 want = WidePosition(pivot, yaw + off, dist, high);
                Vector3 pos = Resolve(pivot + Vector3.up * 0.5f, want);
                if (Vector3.Distance(pos, want) < 0.25f * dist && GoodSpot(pos, subject)) return off;
            }
            return 0f;
        }

        Vector3 WidePosition(Vector3 pivot, float yaw, float dist, bool high)
        {
            return pivot - Dir(yaw) * (dist * 0.75f) + Vector3.up * (high ? dist * 0.6f : 0.5f);
        }

        void LateUpdate()
        {
            if (state == null || state.Head == null || Cam == null) return;

            UpdateMannequin();
            UpdateShot(Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.1f));

            bool viewers = server != null && server.StreamClients > 0;
            if (!viewers && !ForceRender) return;

            float now = Time.realtimeSinceStartup;
            if (now < nextRender) return;
            nextRender = now + 1f / Mathf.Max(1, BroadcastConfig.StreamFps);

            FaceLabelsToCamera();
            Cam.Render();
            RestoreLabels();
            if (viewers) Capture();
        }

        void UpdateMannequin()
        {
            bool show = Angle != CameraAngle.FirstPerson;
            if (mannequin.activeSelf != show) mannequin.SetActive(show);
            if (!show) return;

            Vector3 hp = state.Head.position;
            Vector3 fwd = state.FlatForward;
            Quaternion yaw = Quaternion.LookRotation(fwd, Vector3.up);
            headBall.SetPositionAndRotation(hp, state.Head.rotation);
            float bodyTop = hp.y - 0.2f;
            body.SetPositionAndRotation(new Vector3(hp.x, bodyTop - 0.55f, hp.z) - fwd * 0.05f, yaw);
            if (state.IsDead)
            {
                // fall over
                float t = Mathf.Clamp01((GameEventBus.Now - state.DeathTime) / 0.8f);
                Vector3 pivot = new Vector3(hp.x, hp.y - 1.6f, hp.z);
                body.RotateAround(pivot, yaw * Vector3.right, 80f * t);
                headBall.RotateAround(pivot, yaw * Vector3.right, 80f * t);
            }
        }

        void UpdateShot(float dt)
        {
            Transform cam = Cam.transform;
            Vector3 head = state.IsDead ? state.DeathPosition : state.Head.position;
            UpdateFloor(head);
            Vector3 desiredPos;
            Quaternion desiredRot;
            float posSmooth = 0.15f;
            float rotSharpness = 10f;
            float t = GameEventBus.Now - ShotStartTime;
            Vector3 subject = head - Vector3.up * 0.3f;   // chest height: what the camera must see

            switch (Shot)
            {
                case ShotKind.FPV_Stabilized:
                {
                    desiredPos = state.Head.position;
                    desiredRot = Quaternion.LookRotation(state.Head.forward, Vector3.up);   // removes head roll
                    posSmooth = 0.02f;
                    rotSharpness = 12f;
                    break;
                }
                case ShotKind.WIDE_Overview:
                {
                    Vector3 c = ActionCenter(head);
                    // drift the shot direction towards the action, slowly (max 8 deg/s)
                    Vector3 d = c - head; d.y = 0f;
                    if (d.sqrMagnitude > 4f) shotYaw = Mathf.MoveTowardsAngle(shotYaw, Yaw(d), 8f * dt);
                    float dist = WideDistance(head, c) * (1f - Mathf.Min(0.15f, t * 0.02f));   // slow push-in
                    Vector3 want = WidePosition(c, shotYaw + yawOffset, dist, true);
                    desiredPos = Resolve(c + Vector3.up * 0.5f, want);
                    desiredRot = Quaternion.LookRotation(Vector3.Lerp(c, head, 0.35f) - desiredPos, Vector3.up);
                    posSmooth = 0.45f;
                    rotSharpness = 4f;
                    break;
                }
                case ShotKind.ORBIT_Player:
                {
                    orbitAngle += 12f * dt;
                    Vector3 pivot = head - Vector3.up * 0.35f;
                    Vector3 want = pivot + Dir(orbitAngle) * 3.3f + Vector3.up * 0.9f;
                    desiredPos = Resolve(pivot, want);
                    desiredRot = Quaternion.LookRotation(pivot - desiredPos, Vector3.up);
                    posSmooth = 0.3f;
                    rotSharpness = 5f;
                    break;
                }
                default: // CINE_Action
                {
                    if (state.IsDead)
                    {
                        // crane up and away from where the player fell
                        float k = Mathf.Clamp01(t / 3.5f);
                        float e = k * k * (3f - 2f * k);
                        Vector3 ground = new Vector3(head.x, floorY, head.z);
                        orbitAngle += 10f * dt;
                        Vector3 end = Resolve(ground + Vector3.up * 0.8f, ground + Dir(orbitAngle) * 3f + Vector3.up * 4.5f);
                        desiredPos = Vector3.Lerp(deathStartPos, end, e);
                        Quaternion endRot = Quaternion.LookRotation(ground + Vector3.up * 0.3f - end, Vector3.up);
                        desiredRot = Quaternion.Slerp(deathStartRot, endRot, e);
                        snapNext = true;      // fully scripted move
                        subject = ground + Vector3.up * 0.3f;
                        break;
                    }
                    float p = Mathf.Clamp01(t / 3f);
                    p = p * p * (3f - 2f * p);
                    desiredPos = Resolve(head, CinePosition(head, sideSign, p));
                    // player's shoulder in the foreground, the enemy that died in the middle of frame
                    Vector3 look = Vector3.Lerp(head, cineTarget, 0.6f);
                    if (Vector3.Distance(head, cineTarget) > 12f) look = head + (cineTarget - head).normalized * 7f;
                    desiredRot = Quaternion.LookRotation(look - desiredPos, Vector3.up);
                    posSmooth = 0.2f;
                    rotSharpness = 6f;
                    break;
                }
            }

            // Never below the player's floor (this is what showed the underside of the level).
            if (Shot != ShotKind.FPV_Stabilized) desiredPos.y = Mathf.Max(desiredPos.y, floorY + 0.45f);

            float scale = Mathf.Max(0f, SmoothingScale);
            posSmooth = Mathf.Max(0.001f, posSmooth * scale);
            rotSharpness = rotSharpness / Mathf.Max(0.05f, scale);

            if (snapNext)
            {
                cam.SetPositionAndRotation(desiredPos, desiredRot);
                snapNext = Shot == ShotKind.CINE_Action && state.IsDead;
                velocity = Vector3.zero;
            }
            else
            {
                cam.position = Vector3.SmoothDamp(cam.position, desiredPos, ref velocity, posSmooth, Mathf.Infinity, Mathf.Max(dt, 1e-4f));
                cam.rotation = Quaternion.Slerp(cam.rotation, desiredRot, 1f - Mathf.Exp(-rotSharpness * dt));
            }

            // Visibility watchdog: the director leaves a shot that cannot see the player.
            if (Shot == ShotKind.FPV_Stabilized || CanSee(cam.position, subject)) blockedTime = 0f;
            else blockedTime += dt;

            // Wide: if the view got blocked, look for another clear direction (once a second at most).
            if (Shot == ShotKind.WIDE_Overview && blockedTime > 0.3f && Mathf.Repeat(t, 1f) < dt)
            {
                Vector3 c = ActionCenter(head);
                yawOffset = FindClearOffset(c, head, shotYaw, WideDistance(head, c), true);
            }
        }

        /// <summary>Enemy health labels face the player; turn them to the spectator camera so they are not mirrored.</summary>
        readonly List<Transform> labelT = new List<Transform>();
        readonly List<Quaternion> labelR = new List<Quaternion>();

        void FaceLabelsToCamera()
        {
            labelT.Clear(); labelR.Clear();
            if (Angle == CameraAngle.FirstPerson) return;
            Vector3 cp = Cam.transform.position;
            foreach (var e in state.Enemies)
            {
                if (e == null || e.TextMeshPro == null) continue;
                Transform lt = e.TextMeshPro.transform;
                labelT.Add(lt); labelR.Add(lt.rotation);
                Vector3 d = lt.position - cp;
                if (d.sqrMagnitude > 1e-4f) lt.rotation = Quaternion.LookRotation(d, Vector3.up);
            }
        }

        void RestoreLabels()
        {
            for (int i = 0; i < labelT.Count; i++) if (labelT[i] != null) labelT[i].rotation = labelR[i];
            labelT.Clear(); labelR.Clear();
        }

        /// <summary>Pull the camera in front of walls between the subject and the desired spot.</summary>
        Vector3 Resolve(Vector3 from, Vector3 to)
        {
            Vector3 d = to - from;
            float len = d.magnitude;
            if (len < 1e-3f) return to;
            RaycastHit hit;
            if (Physics.SphereCast(from, 0.2f, d / len, out hit, len, envMask, QueryTriggerInteraction.Ignore))
                return from + d / len * Mathf.Max(0.3f, hit.distance - 0.05f);
            return to;
        }

        // ------------------------------------------------------------------
        // Frame capture -> JPEG -> web stream
        // ------------------------------------------------------------------
        void Capture()
        {
            if (readbackPending) return;
            if (BroadcastConfig.UseAsyncReadback && SystemInfo.supportsAsyncGPUReadback)
            {
                readbackPending = true;
                AsyncGPUReadback.Request(Target, 0, TextureFormat.RGB24, OnReadback);
            }
            else
            {
                CaptureSync();
            }
        }

        Texture2D syncTex;
        void CaptureSync()
        {
            if (syncTex == null) syncTex = new Texture2D(Target.width, Target.height, TextureFormat.RGB24, false);
            var prev = RenderTexture.active;
            RenderTexture.active = Target;
            syncTex.ReadPixels(new Rect(0, 0, Target.width, Target.height), 0, 0, false);
            syncTex.Apply(false);
            RenderTexture.active = prev;
            byte[] jpg = syncTex.EncodeToJPG(BroadcastConfig.JpegQuality);
            server.PublishFrame(jpg);
            CountFrame();
        }

        void OnReadback(AsyncGPUReadbackRequest req)
        {
            readbackPending = false;
            if (req.hasError || server == null) return;
            NativeArray<byte> data = req.GetData<byte>();
            int w = req.width, h = req.height;
            byte[] buf = RentBuffer(data.Length);
            data.CopyTo(buf);
            bool flip = BroadcastConfig.FlipStreamVertically;
            int quality = BroadcastConfig.JpegQuality;
            var srv = server;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (flip) FlipRows(buf, w * 3, h);
                    byte[] jpg = ImageConversion.EncodeArrayToJPG(buf, GraphicsFormat.R8G8B8_SRGB, (uint)w, (uint)h, 0, quality);
                    srv.PublishFrame(jpg);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[Spectator] JPEG encode failed: " + ex.Message);
                }
                finally
                {
                    ReturnBuffer(buf);
                }
            });
            CountFrame();
        }

        void CountFrame()
        {
            encodedFrames++;
            float now = Time.realtimeSinceStartup;
            if (now - fpsWindowStart >= 1f)
            {
                MeasuredStreamFps = encodedFrames / (now - fpsWindowStart);
                encodedFrames = 0;
                fpsWindowStart = now;
            }
        }

        static void FlipRows(byte[] buf, int stride, int h)
        {
            var tmp = new byte[stride];
            for (int y = 0; y < h / 2; y++)
            {
                int a = y * stride, b = (h - 1 - y) * stride;
                Buffer.BlockCopy(buf, a, tmp, 0, stride);
                Buffer.BlockCopy(buf, b, buf, a, stride);
                Buffer.BlockCopy(tmp, 0, buf, b, stride);
            }
        }

        byte[] RentBuffer(int len)
        {
            lock (poolLock)
            {
                while (bufferPool.Count > 0)
                {
                    var b = bufferPool.Pop();
                    if (b.Length == len) return b;
                }
            }
            return new byte[len];
        }

        void ReturnBuffer(byte[] b)
        {
            lock (poolLock) { if (bufferPool.Count < 4) bufferPool.Push(b); }
        }

        void OnDestroy()
        {
            if (Target != null) { Target.Release(); Destroy(Target); }
            if (syncTex != null) Destroy(syncTex);
        }
    }
}
