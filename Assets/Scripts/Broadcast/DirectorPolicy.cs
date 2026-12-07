using System.Collections.Generic;
using UnityEngine;

namespace VGuns.Broadcast
{
    /// <summary>
    /// Feature vector the director sees every tick (also logged to director_ticks.csv).
    /// </summary>
    public static class DirectorFeatures
    {
        public static readonly string[] Names =
        {
            "health_frac", "low_health", "enemies_alive", "nearest_enemy_dist", "enemies_in_range",
            "shots_2s", "hits_taken_3s", "kills_3s", "head_ang_speed", "player_speed",
            "time_in_shot", "cur_fpv", "cur_wide", "cur_orbit", "cur_cine",
            "dead", "kill_recent", "hit_recent", "wave_recent", "reloading", "bullet_time"
        };

        public const int Count = 21;

        public const int HealthFrac = 0, LowHealth = 1, EnemiesAlive = 2, NearestDist = 3, InRange = 4,
                         Shots = 5, HitsTaken = 6, Kills = 7, HeadAngSpeed = 8, PlayerSpeed = 9,
                         TimeInShot = 10, CurFpv = 11, Dead = 15, KillRecent = 16, HitRecent = 17,
                         WaveRecent = 18, Reloading = 19, BulletTime = 20;

        public static void Build(GameStateTracker s, CameraAngle current, float timeInShot, float[] f)
        {
            float now = s.Now;
            f[0] = s.HealthFrac;
            f[1] = s.HealthFrac < 0.35f ? 1f : 0f;
            f[2] = Mathf.Clamp01(s.Enemies.Count / 8f);
            f[3] = s.NearestEnemy != null ? Mathf.Clamp01(s.NearestEnemyDist / 25f) : 1f;
            f[4] = Mathf.Clamp01(s.EnemiesInRange / 4f);
            f[5] = Mathf.Clamp01(s.ShotsInLast(2f) / 6f);
            f[6] = Mathf.Clamp01(s.HitsInLast(3f) / 3f);
            f[7] = Mathf.Clamp01(s.KillsInLast(3f) / 3f);
            f[8] = Mathf.Clamp01(s.HeadAngularSpeed / 180f);
            f[9] = Mathf.Clamp01(s.PlayerSpeed / 3f);
            f[10] = Mathf.Clamp(timeInShot / 12f, 0f, 1.5f);
            for (int i = 0; i < CameraTaxonomy.AngleCount; i++) f[CurFpv + i] = (int)current == i ? 1f : 0f;
            f[15] = s.IsDead ? 1f : 0f;
            f[16] = now - s.LastKillTime <= 1.5f ? 1f : 0f;
            f[17] = now - s.LastHitTime <= 1.0f ? 1f : 0f;
            f[18] = now - s.LastWaveTime <= 3.0f ? 1f : 0f;
            f[19] = s.IsReloading ? 1f : 0f;
            f[20] = s.BulletTime ? 1f : 0f;
        }
    }

    /// <summary>
    /// Utility-scoring camera brain. Every angle gets a score built from named, weighted
    /// considerations (shooting, enemies around, head motion, events, shot fatigue...).
    /// The highest score wins; each contribution is kept so every cut can be explained.
    /// Deterministic: the same situation always gives the same choice.
    /// </summary>
    public class DirectorPolicy
    {
        public string Name { get { return "Utility director v2 (4 angles)"; } }
        public bool Loaded { get { return true; } }
        public float ValAccuracy { get { return 0f; } }
        public int TrainSamples { get { return 0; } }
        public int HumanSamples { get { return 0; } }

        /// <summary>Raw utility per angle from the last Score() call.</summary>
        public readonly float[] Scores = new float[CameraTaxonomy.AngleCount];

        struct Term { public float Value; public string Text; }
        readonly List<Term>[] terms =
        {
            new List<Term>(), new List<Term>(), new List<Term>(), new List<Term>()
        };

        /// <summary>Comfortable shot length per angle before the shot starts to feel stale.</summary>
        static readonly float[] Typical = { 9f, 5f, 6f, 2.6f };

        public static DirectorPolicy Load(string telemetryRoot)
        {
            return new DirectorPolicy();
        }

        void Add(CameraAngle a, float v, string why)
        {
            if (Mathf.Abs(v) < 1e-4f) return;
            Scores[(int)a] += v;
            if (why != null) terms[(int)a].Add(new Term { Value = v, Text = why });
        }

        /// <summary>
        /// Scores the four angles and writes softmax probabilities into probs.
        /// cinematicAllowed = false while the cinematic cooldown is running.
        /// </summary>
        public void Predict(float[] f, CameraAngle current, float held, bool cinematicAllowed, float[] probs)
        {
            for (int i = 0; i < Scores.Length; i++) { Scores[i] = 0f; terms[i].Clear(); }

            float enemies = f[DirectorFeatures.EnemiesAlive] * 8f;
            float inRange = f[DirectorFeatures.InRange];
            float shots = f[DirectorFeatures.Shots];
            float angs = f[DirectorFeatures.HeadAngSpeed];
            float steady = 1f - Mathf.Min(angs, 1f);

            if (f[DirectorFeatures.Dead] > 0.5f)
            {
                Add(CameraAngle.Cinematic, 10f, "player died");
                Add(CameraAngle.FirstPerson, -10f, null);
                Finish(current, held, probs, true);
                return;
            }

            // Base preference: the player's own view is the default broadcast angle.
            Add(CameraAngle.FirstPerson, 1.2f, null);
            Add(CameraAngle.Wide, 0.3f, null);
            Add(CameraAngle.Orbit, 0.4f, null);
            Add(CameraAngle.Cinematic, -3f, null);

            // Fighting: show what the player is aiming at.
            Add(CameraAngle.FirstPerson, 2.0f * shots * steady, "shooting with steady aim");
            Add(CameraAngle.FirstPerson, 1.0f * inRange * steady, "enemy in front");

            // Fast head turns make the first-person view unwatchable.
            if (angs > 0.45f)
            {
                float k = (angs - 0.45f) / 0.55f;
                Add(CameraAngle.FirstPerson, -3f * k, null);
                Add(CameraAngle.Wide, 1.6f * k, "fast head motion");
                Add(CameraAngle.Orbit, 0.6f * k, "fast head motion");
            }

            // Several enemies: the wide shot explains the fight.
            if (enemies >= 3f) Add(CameraAngle.Wide, 1.3f * Mathf.Clamp01((enemies - 2f) / 4f) * (1f - 0.6f * shots), Mathf.RoundToInt(enemies) + " enemies around");
            if (f[DirectorFeatures.HitRecent] > 0.5f) Add(CameraAngle.Wide, 1.0f, "player under fire");
            Add(CameraAngle.Wide, 0.6f * f[DirectorFeatures.HitsTaken], null);
            if (f[DirectorFeatures.WaveRecent] > 0.5f) Add(CameraAngle.Wide, 3.0f, "new wave");

            // Quiet moments: show the player.
            if (enemies < 0.5f && shots < 0.01f)
            {
                Add(CameraAngle.Orbit, 2.0f, "downtime");
                Add(CameraAngle.FirstPerson, -0.4f, null);
            }
            if (f[DirectorFeatures.Reloading] > 0.5f)
            {
                if (inRange > 0.01f) Add(CameraAngle.Wide, 0.6f, "reloading under pressure");
                else Add(CameraAngle.Orbit, 0.7f, "reloading");
            }
            if (f[DirectorFeatures.LowHealth] > 0.5f) Add(CameraAngle.Orbit, 0.5f, "low health");

            // Big moments: cinematic.
            if (f[DirectorFeatures.KillRecent] > 0.5f)
                Add(CameraAngle.Cinematic, 4.5f + 1.5f * f[DirectorFeatures.Kills], f[DirectorFeatures.Kills] > 0.5f ? "multi-kill" : "enemy killed");
            if (f[DirectorFeatures.BulletTime] > 0.5f) Add(CameraAngle.Cinematic, 3.5f, "bullet time");
            if (!cinematicAllowed) Scores[(int)CameraAngle.Cinematic] = -20f;

            Finish(current, held, probs, false);
        }

        void Finish(CameraAngle current, float held, float[] probs, bool dead)
        {
            int c = (int)current;
            if (!dead)
            {
                // Hysteresis: a fresh shot is worth keeping; a stale one loses value.
                if (held < Typical[c]) Add(current, 0.6f, null);
                else Add(current, -0.45f * (held - Typical[c]), null);
            }
            for (int i = 0; i < probs.Length; i++) probs[i] = Scores[i];
            Softmax(probs, 1.5f);
        }

        /// <summary>Top positive reasons behind an angle's score, e.g. "shooting with steady aim, enemy in front".</summary>
        public string Why(CameraAngle a, int max)
        {
            var list = new List<Term>(terms[(int)a]);
            list.RemoveAll(t => t.Value <= 0f);
            list.Sort((x, y) => y.Value.CompareTo(x.Value));
            var parts = new List<string>();
            for (int i = 0; i < list.Count && parts.Count < max; i++)
                if (!parts.Contains(list[i].Text)) parts.Add(list[i].Text);
            return string.Join(", ", parts.ToArray());
        }

        public static void Softmax(float[] v, float temperature)
        {
            float m = v[0];
            for (int i = 1; i < v.Length; i++) m = Mathf.Max(m, v[i]);
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) { v[i] = Mathf.Exp((v[i] - m) * temperature); sum += v[i]; }
            for (int i = 0; i < v.Length; i++) v[i] /= sum;
        }
    }

    /// <summary>
    /// Naive one-rule-per-situation baseline the AI panel compares against
    /// (kill -> cinematic, wave -> wide, no enemies -> orbit, else first person).
    /// </summary>
    public static class HeuristicDirector
    {
        public static void Predict(float[] f, float[] p)
        {
            int pick;
            if (f[DirectorFeatures.Dead] > 0.5f || f[DirectorFeatures.KillRecent] > 0.5f || f[DirectorFeatures.BulletTime] > 0.5f) pick = (int)CameraAngle.Cinematic;
            else if (f[DirectorFeatures.WaveRecent] > 0.5f) pick = (int)CameraAngle.Wide;
            else if (f[DirectorFeatures.EnemiesAlive] < 0.01f) pick = (int)CameraAngle.Orbit;
            else pick = (int)CameraAngle.FirstPerson;
            for (int i = 0; i < p.Length; i++) p[i] = i == pick ? 0.7f : 0.1f;
        }
    }
}
