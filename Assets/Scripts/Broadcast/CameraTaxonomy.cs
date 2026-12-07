using System.Globalization;
using System.IO;
using System.Text;

namespace VGuns.Broadcast
{
    /// <summary>The four camera angles the director AI chooses between.</summary>
    public enum CameraAngle
    {
        FirstPerson = 0,
        Wide = 1,
        Orbit = 2,
        Cinematic = 3
    }

    /// <summary>Concrete shots: one per angle (the rig adapts the framing to the situation).</summary>
    public enum ShotKind
    {
        FPV_Stabilized = 0,
        WIDE_Overview = 1,
        ORBIT_Player = 2,
        CINE_Action = 3
    }

    public enum ShotSize { CloseUp, Medium, MediumWide, Wide }
    public enum ShotHeight { EyeLevel, High, Low, Overhead }
    public enum ShotMovement { HeadLocked, Follow, Orbit, Crane, Dolly }

    public class ShotSpec
    {
        public ShotKind Kind;
        public CameraAngle Angle;
        public string Label;
        public ShotSize Size;
        public ShotHeight Height;
        public ShotMovement Movement;
        public string Subject;
        public float FieldOfView;
        public float MinHold;
        public float MaxHold;
        public string Triggers;
        public string Purpose;
    }

    /// <summary>
    /// Camera taxonomy for VGuns. Angle (what the AI decides) -> Shot (how the rig frames it).
    /// The same table is written to every telemetry session as camera_taxonomy.csv and
    /// documented in Docs/CameraTaxonomy.md.
    /// </summary>
    public static class CameraTaxonomy
    {
        public const int AngleCount = 4;

        public static readonly ShotSpec[] Shots =
        {
            new ShotSpec { Kind = ShotKind.FPV_Stabilized, Angle = CameraAngle.FirstPerson, Label = "First person",
                Size = ShotSize.CloseUp, Height = ShotHeight.EyeLevel, Movement = ShotMovement.HeadLocked,
                Subject = "player view", FieldOfView = 80f, MinHold = 3f, MaxHold = 14f,
                Triggers = "active shooting; steady aiming; enemy close in front",
                Purpose = "Player's own view with head jitter and roll removed so viewers do not get motion sick" },

            new ShotSpec { Kind = ShotKind.WIDE_Overview, Angle = CameraAngle.Wide, Label = "Wide",
                Size = ShotSize.Wide, Height = ShotHeight.High, Movement = ShotMovement.Crane,
                Subject = "player + nearby enemies", FieldOfView = 62f, MinHold = 3f, MaxHold = 8f,
                Triggers = "wave started; several enemies around; player under fire; fast head motion",
                Purpose = "High three-quarter shot behind the player that shows the arena and where the enemies are" },

            new ShotSpec { Kind = ShotKind.ORBIT_Player, Angle = CameraAngle.Orbit, Label = "Orbit",
                Size = ShotSize.MediumWide, Height = ShotHeight.EyeLevel, Movement = ShotMovement.Orbit,
                Subject = "player avatar", FieldOfView = 58f, MinHold = 3f, MaxHold = 9f,
                Triggers = "downtime; between waves; reloading; low health",
                Purpose = "Slow orbit around the player during quiet moments" },

            new ShotSpec { Kind = ShotKind.CINE_Action, Angle = CameraAngle.Cinematic, Label = "Cinematic",
                Size = ShotSize.Medium, Height = ShotHeight.EyeLevel, Movement = ShotMovement.Dolly,
                Subject = "player + enemy that just died (or the player's death)", FieldOfView = 50f, MinHold = 2.2f, MaxHold = 3.6f,
                Triggers = "enemy killed; multi-kill; bullet time; player death",
                Purpose = "Short dramatic side-on shot with a slow push-in, then back to the game" },
        };

        public static ShotSpec Get(ShotKind kind)
        {
            return Shots[(int)kind];
        }

        public static CameraAngle AngleOf(ShotKind kind)
        {
            return Shots[(int)kind].Angle;
        }

        public static string Code(CameraAngle angle)
        {
            switch (angle)
            {
                case CameraAngle.FirstPerson: return "FPV";
                case CameraAngle.Wide: return "WIDE";
                case CameraAngle.Orbit: return "ORBIT";
                default: return "CINE";
            }
        }

        public static bool TryParseCode(string code, out CameraAngle angle)
        {
            angle = CameraAngle.FirstPerson;
            if (string.IsNullOrEmpty(code)) return false;
            switch (code.Trim().ToUpperInvariant())
            {
                case "FPV": case "FIRST": case "1": angle = CameraAngle.FirstPerson; return true;
                case "WIDE": case "2": angle = CameraAngle.Wide; return true;
                case "ORBIT": case "3": angle = CameraAngle.Orbit; return true;
                case "CINE": case "CINEMATIC": case "4": angle = CameraAngle.Cinematic; return true;
            }
            return false;
        }

        public static string ShotName(ShotKind kind)
        {
            switch (kind)
            {
                case ShotKind.FPV_Stabilized: return "Stabilized";
                case ShotKind.WIDE_Overview: return "Overview";
                case ShotKind.ORBIT_Player: return "Player orbit";
                default: return "Action";
            }
        }

        public static ShotKind ShotOf(CameraAngle angle)
        {
            return (ShotKind)(int)angle;
        }

        public static void WriteCsv(string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine("shot_id,angle,label,shot_size,height,movement,subject,fov,min_hold_s,max_hold_s,triggers,purpose");
            foreach (var s in Shots)
            {
                sb.Append(s.Kind).Append(',')
                  .Append(Code(s.Angle)).Append(',')
                  .Append(Csv.Escape(s.Label)).Append(',')
                  .Append(s.Size).Append(',')
                  .Append(s.Height).Append(',')
                  .Append(s.Movement).Append(',')
                  .Append(Csv.Escape(s.Subject)).Append(',')
                  .Append(s.FieldOfView.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.MinHold.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.MaxHold.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv.Escape(s.Triggers)).Append(',')
                  .Append(Csv.Escape(s.Purpose)).AppendLine();
            }
            File.WriteAllText(path, sb.ToString());
        }
    }
}
