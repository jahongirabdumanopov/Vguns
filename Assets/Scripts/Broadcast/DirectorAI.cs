using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace VGuns.Broadcast
{
    public enum DecisionSource { AI, Viewer, Rule }

    public class DirectorDecision
    {
        public float Time;
        public ShotKind FromShot;
        public ShotKind ToShot;
        public DecisionSource Source;
        public string Trigger;
        public float Confidence;
        public float[] Probs = new float[CameraTaxonomy.AngleCount];
        public float HeldSeconds;
        public string Reason;
    }

    public class DirectorMetrics
    {
        public int Ticks, Cuts, EventCuts;
        public int RuleAgree;
        public int HumanTicks, HumanAgree;
        public int RatingsUp, RatingsDown;
        public float ConfidenceSum;
        public float LatencySum;
        public readonly float[] AngleTime = new float[CameraTaxonomy.AngleCount];
        public readonly List<float> ShotLengths = new List<float>();

        public float AvgConfidence { get { return Ticks > 0 ? ConfidenceSum / Ticks : 0f; } }
        public float RuleAgreement { get { return Ticks > 0 ? (float)RuleAgree / Ticks : 0f; } }
        public float HumanAgreement { get { return HumanTicks > 0 ? (float)HumanAgree / HumanTicks : 0f; } }
        public float Approval { get { int n = RatingsUp + RatingsDown; return n > 0 ? (float)RatingsUp / n : 0f; } }
        public float AvgEventLatency { get { return EventCuts > 0 ? LatencySum / EventCuts : 0f; } }

        public float AvgShotLength
        {
            get
            {
                if (ShotLengths.Count == 0) return 0f;
                float s = 0f; foreach (var l in ShotLengths) s += l; return s / ShotLengths.Count;
            }
        }

        public float CutsPerMinute(float sessionSeconds)
        {
            return sessionSeconds > 1f ? Cuts / (sessionSeconds / 60f) : 0f;
        }

        public float SharePct(CameraAngle a)
        {
            float total = 0f;
            foreach (var x in AngleTime) total += x;
            return total > 0f ? 100f * AngleTime[(int)a] / total : 0f;
        }
    }

    /// <summary>
    /// AI camera director with four angles: First person, Wide, Orbit, Cinematic.
    /// Every tick the utility brain (DirectorPolicy) scores the angles from the game state.
    /// Broadcast shot grammar on top of it:
    ///   - minimum hold per shot, and a challenger must win for ConfirmTime before a cut (no ping-pong)
    ///   - events cut straight to their angle: kill / multi-kill / bullet time -> Cinematic, new wave -> Wide
    ///   - Cinematic is a short moment (about 2.5 s) with a cooldown so it stays special
    ///   - shot fatigue lowers the score of a shot held too long
    ///   - if the spectator camera cannot see the player, leave that shot
    ///   - player death: Cinematic, held
    /// A viewer can override from the web page / VR AI Director app; the AI keeps scoring and the
    /// human choice is logged.
    /// </summary>
    public class DirectorAI : MonoBehaviour
    {
        // Tunables
        public float TickInterval = 0.2f;
        public float MinHold = 3f;
        public float EventMinHold = 0.8f;
        public float ConfirmTime = 0.6f;
        public float SwitchMargin = 0.35f;
        public float CinematicCooldown = 6f;
        public float BlockedTolerance = 0.8f;

        public DirectorPolicy Policy { get; private set; }
        public DirectorMetrics Metrics { get; private set; }
        public CameraAngle CurrentAngle { get { return rig.Angle; } }
        public ShotKind CurrentShot { get { return rig.Shot; } }
        public readonly float[] Probs = new float[CameraTaxonomy.AngleCount];
        public readonly float[] RuleProbs = new float[CameraTaxonomy.AngleCount];
        public CameraAngle AiChoice { get; private set; }
        public bool HasOverride { get; private set; }
        public CameraAngle OverrideAngle { get; private set; }
        /// <summary>Exact shot held while overriding (set by ForceShot, e.g. from the VR AI Director app).</summary>
        public ShotKind? LockedShot { get; private set; }
        public DirectorDecision LastDecision { get; private set; }
        public readonly List<DirectorDecision> RecentDecisions = new List<DirectorDecision>();
        public string ActiveTrigger { get { return pendingTrigger.HasValue ? pendingTrigger.Value.ToString() : ""; } }
        public float TimeInShot { get { return GameEventBus.Now - rig.ShotStartTime; } }

        GameStateTracker state;
        SpectatorRig rig;
        TelemetryRecorder telemetry;

        readonly float[] features = new float[DirectorFeatures.Count];
        float nextTick;
        GameEventType? pendingTrigger;
        float pendingTriggerTime;
        float lastCinematicEnd = -999f;
        bool deathHandled;
        int challenger = -1;
        float challengerSince;

        public void Init(GameStateTracker s, SpectatorRig r, TelemetryRecorder t)
        {
            state = s; rig = r; telemetry = t;
            Metrics = new DirectorMetrics();
            Policy = DirectorPolicy.Load(TelemetryPaths.Root);
            GameEventBus.OnEvent += OnGameEvent;
            AiChoice = CameraAngle.FirstPerson;
        }

        void OnDestroy()
        {
            GameEventBus.OnEvent -= OnGameEvent;
        }

        /// <summary>Events that are allowed to cut early. PlayerHit is deliberately not one: it fires constantly in a fight.</summary>
        static int Priority(GameEventType t)
        {
            switch (t)
            {
                case GameEventType.PlayerDeath: return 5;
                case GameEventType.MultiKill: return 4;
                case GameEventType.EnemyKilled: return 3;
                case GameEventType.BulletTimeStarted: return 3;
                case GameEventType.WaveStarted: return 2;
                default: return 0;
            }
        }

        void OnGameEvent(GameEvent e)
        {
            int p = Priority(e.Type);
            if (p == 0) return;
            if (!pendingTrigger.HasValue || p >= Priority(pendingTrigger.Value))
            {
                pendingTrigger = e.Type;
                pendingTriggerTime = e.SessionTime;
            }
            nextTick = 0f;   // react on the next frame, not the next tick
        }

        /// <summary>Lock one exact shot (manual camera) until SetOverride(null) returns control to the AI.</summary>
        public void ForceShot(ShotKind shot)
        {
            SetOverride(CameraTaxonomy.AngleOf(shot));
            LockedShot = shot;
        }

        public void SetOverride(CameraAngle? angle)
        {
            LockedShot = null;
            HasOverride = angle.HasValue;
            if (angle.HasValue)
            {
                OverrideAngle = angle.Value;
                GameEventBus.Raise(GameEventType.ViewerOverride, state.Head.position, "viewer", "", (int)angle.Value, CameraTaxonomy.Code(angle.Value));
            }
            else
            {
                GameEventBus.Raise(GameEventType.ViewerOverride, state.Head.position, "viewer", "", -1, "AUTO");
            }
            nextTick = 0f;
        }

        public void Rate(int rating, string source)
        {
            if (rating > 0) Metrics.RatingsUp++; else Metrics.RatingsDown++;
            float now = GameEventBus.Now;
            telemetry.LogRating(now, rating > 0 ? 1 : -1, source, TimeInShot, LastDecision != null ? LastDecision.Reason : "");
            GameEventBus.Raise(GameEventType.ViewerRating, state.Head.position, source, rig.Shot.ToString(), rating > 0 ? 1 : -1, "");
        }

        void Update()
        {
            if (state == null || rig == null) return;

            float now = GameEventBus.Now;
            Metrics.AngleTime[(int)rig.Angle] += Time.unscaledDeltaTime;

            if (pendingTrigger.HasValue && now - pendingTriggerTime > 2f) pendingTrigger = null;

            if (state.IsPaused) return;
            if (Time.realtimeSinceStartup < nextTick) return;
            nextTick = Time.realtimeSinceStartup + TickInterval;
            Tick(now);
        }

        bool CinematicAllowed(float now)
        {
            if (rig.Angle == CameraAngle.Cinematic) return true;
            if (pendingTrigger == GameEventType.MultiKill) return true;
            return now - lastCinematicEnd > CinematicCooldown;
        }

        /// <summary>Which angle an event asks for, or null if the event does not force a cut.</summary>
        CameraAngle? EventAngle(GameEventType t, float now)
        {
            switch (t)
            {
                case GameEventType.EnemyKilled:
                case GameEventType.MultiKill:
                case GameEventType.BulletTimeStarted:
                    return CinematicAllowed(now) ? CameraAngle.Cinematic : (CameraAngle?)null;
                case GameEventType.WaveStarted:
                    return CameraAngle.Wide;
                default:
                    return null;
            }
        }

        void Tick(float now)
        {
            Metrics.Ticks++;
            CameraAngle current = rig.Angle;
            float held = now - rig.ShotStartTime;

            DirectorFeatures.Build(state, current, held, features);
            Policy.Predict(features, current, held, CinematicAllowed(now), Probs);
            HeuristicDirector.Predict(features, RuleProbs);

            int best = ArgMax(Policy.Scores);
            AiChoice = (CameraAngle)best;
            Metrics.ConfidenceSum += Probs[best];
            if (best == ArgMax(RuleProbs)) Metrics.RuleAgree++;

            string trigger = pendingTrigger.HasValue ? pendingTrigger.Value.ToString() : "";
            string humanLabel = "";
            var spec = CameraTaxonomy.Get(rig.Shot);

            if (HasOverride)
            {
                humanLabel = CameraTaxonomy.Code(OverrideAngle);
                Metrics.HumanTicks++;
                if (AiChoice == OverrideAngle) Metrics.HumanAgree++;
                if (current != OverrideAngle)
                    Cut(OverrideAngle, trigger, DecisionSource.Viewer, "Viewer override -> " + humanLabel, held, false);
                pendingTrigger = null;
                challenger = -1;
            }
            else if (state.IsDead)
            {
                if (!deathHandled)
                {
                    deathHandled = true;
                    Cut(CameraAngle.Cinematic, "PlayerDeath", DecisionSource.AI, "PlayerDeath -> CINE: player died, show the fall", held, true);
                }
                pendingTrigger = null;
            }
            else
            {
                deathHandled = false;
                CameraAngle? evAngle = pendingTrigger.HasValue ? EventAngle(pendingTrigger.Value, now) : null;
                bool minHeld = held >= Mathf.Max(MinHold, spec.MinHold);

                // 1. Events cut straight to their angle.
                if (evAngle.HasValue && current != evAngle.Value && held >= EventMinHold)
                {
                    CameraAngle to = evAngle.Value;
                    Cut(to, trigger, DecisionSource.AI, Explain(to, trigger), held, true);
                    pendingTrigger = null;
                    challenger = -1;
                }
                // 2. The spectator camera cannot see the player: leave the shot.
                else if (current != CameraAngle.FirstPerson && rig.BlockedSeconds > BlockedTolerance)
                {
                    int alt = BestOther(current, true);
                    Cut((CameraAngle)alt, "Blocked", DecisionSource.Rule, "Camera view blocked by the level -> " + CameraTaxonomy.Code((CameraAngle)alt), held, false);
                    challenger = -1;
                }
                // 3. Cinematic is a moment, not a state.
                else if (current == CameraAngle.Cinematic && held >= spec.MaxHold)
                {
                    int alt = BestOther(current, false);
                    Cut((CameraAngle)alt, "CineEnd", DecisionSource.Rule, "Cinematic moment over -> " + CameraTaxonomy.Code((CameraAngle)alt) + Because((CameraAngle)alt), held, false);
                    challenger = -1;
                }
                // 4. Utility switch, only after a minimum hold and if the challenger keeps winning.
                else if (best != (int)current && minHeld && Policy.Scores[best] - Policy.Scores[(int)current] > SwitchMargin)
                {
                    if (challenger != best) { challenger = best; challengerSince = now; }
                    if (now - challengerSince >= ConfirmTime)
                    {
                        Cut(AiChoice, trigger, DecisionSource.AI, Explain(AiChoice, trigger), held, false);
                        challenger = -1;
                    }
                }
                else
                {
                    challenger = -1;
                }
                // 5. Hard safety net in case scores tie for a long time.
                if (rig.Angle == current && held > spec.MaxHold + 6f)
                {
                    int alt = BestOther(current, false);
                    Cut((CameraAngle)alt, "MaxHold", DecisionSource.Rule, "Held " + held.ToString("0.0") + "s -> " + CameraTaxonomy.Code((CameraAngle)alt), held, false);
                }

                // An event that could not be used (e.g. kill during the cinematic cooldown) is dropped.
                if (pendingTrigger.HasValue && (evAngle == null || current == evAngle.Value) && held >= EventMinHold) pendingTrigger = null;
            }

            telemetry.LogTick(now, features, Probs, RuleProbs, AiChoice, rig.Angle, humanLabel, HasOverride, trigger);
        }

        int BestOther(CameraAngle current, bool preferFirstPerson)
        {
            if (preferFirstPerson) return (int)CameraAngle.FirstPerson;
            int alt = -1;
            for (int i = 0; i < Probs.Length; i++)
            {
                if (i == (int)current || i == (int)CameraAngle.Cinematic) continue;
                if (alt < 0 || Policy.Scores[i] > Policy.Scores[alt]) alt = i;
            }
            return alt;
        }

        void Cut(CameraAngle angle, string trigger, DecisionSource source, string reason, float held, bool fromEvent)
        {
            GameEventType? trig = null;
            if (!string.IsNullOrEmpty(trigger) && System.Enum.IsDefined(typeof(GameEventType), trigger))
                trig = (GameEventType)System.Enum.Parse(typeof(GameEventType), trigger);

            ShotKind from = rig.Shot;
            ShotKind to = HasOverride && LockedShot.HasValue ? LockedShot.Value : CameraTaxonomy.ShotOf(angle);
            if (CameraTaxonomy.AngleOf(from) == CameraAngle.Cinematic && angle != CameraAngle.Cinematic) lastCinematicEnd = GameEventBus.Now;

            var d = new DirectorDecision
            {
                Time = GameEventBus.Now,
                FromShot = from,
                ToShot = to,
                Source = source,
                Trigger = string.IsNullOrEmpty(trigger) ? "-" : trigger,
                Confidence = Probs[(int)angle],
                HeldSeconds = held,
                Reason = reason + " | " + CameraTaxonomy.ShotName(to)
            };
            System.Array.Copy(Probs, d.Probs, Probs.Length);

            Metrics.Cuts++;
            Metrics.ShotLengths.Add(held);
            if (fromEvent && trig.HasValue)
            {
                Metrics.EventCuts++;
                Metrics.LatencySum += Mathf.Max(0f, GameEventBus.Now - pendingTriggerTime);
            }

            rig.SetShot(to);
            LastDecision = d;
            RecentDecisions.Add(d);
            if (RecentDecisions.Count > 12) RecentDecisions.RemoveAt(0);
            telemetry.LogDecision(d);
            GameEventBus.Raise(GameEventType.CameraCut, rig.Cam.transform.position, source.ToString(), to.ToString(), d.Confidence,
                CameraTaxonomy.Code(CameraTaxonomy.AngleOf(from)) + "->" + CameraTaxonomy.Code(angle));
        }

        string Because(CameraAngle a)
        {
            string why = Policy.Why(a, 2);
            return string.IsNullOrEmpty(why) ? "" : " (" + why + ")";
        }

        /// <summary>Human-readable reason: the trigger, the angle, its confidence and the top scoring considerations.</summary>
        string Explain(CameraAngle chosen, string trigger)
        {
            var sb = new StringBuilder();
            sb.Append(string.IsNullOrEmpty(trigger) ? "Situation" : trigger)
              .Append(" -> ").Append(CameraTaxonomy.Code(chosen))
              .Append(" (p=").Append(Probs[(int)chosen].ToString("0.00")).Append(")");
            string why = Policy.Why(chosen, 3);
            if (!string.IsNullOrEmpty(why)) sb.Append(": ").Append(why);
            return sb.ToString();
        }

        static int ArgMax(float[] p)
        {
            int b = 0;
            for (int i = 1; i < p.Length; i++) if (p[i] > p[b]) b = i;
            return b;
        }
    }
}
