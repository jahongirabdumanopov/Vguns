using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// VGun → VR AI Director: Windows PC-VR build (64-bit, Mono, release).
/// Menu: VGun ▸ Build Windows x86_64 (VR AI Director)
/// Builds into ~/Desktop/VGun-Windows/VGun.exe and writes Logs/VGunWindowsBuild.log.
/// </summary>
public static class VGunWindowsBuild
{
    const string ExeName = "VGun.exe";

    static string OutputDir
    {
        get
            {
                string home = Environment.GetEnvironmentVariable("HOME");
                if (string.IsNullOrEmpty(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(home, "Desktop", "VGun-Windows");
            }
    }

    static string LogPath
    {
        get { return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "VGunWindowsBuild.log")); }
    }

    [MenuItem("VGun/Build Windows x86_64 (VR AI Director)")]
    public static void Build()
    {
        var log = new StringBuilder();
        log.AppendLine("VGun Windows build " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        try
        {
            // Settings the VR AI Director packager needs.
            // OpenXR validates the *active* platform, so switch it to Windows x64 first ("Switch Platform").
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            {
                bool switched = EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, BuildTarget.StandaloneWindows64);
                log.AppendLine("Switched active platform to Windows x64: " + switched);
            }
            log.AppendLine("Active platform: " + EditorUserBuildSettings.activeBuildTarget);
            EditorUserBuildSettings.selectedStandaloneTarget = BuildTarget.StandaloneWindows64;
            EditorUserBuildSettings.development = false;
            EditorUserBuildSettings.connectProfiler = false;
            EditorUserBuildSettings.allowDebugging = false;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, ScriptingImplementation.Mono2x);

            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            log.AppendLine("Scenes: " + string.Join(", ", scenes));
            log.AppendLine("Scripting backend: " + PlayerSettings.GetScriptingBackend(BuildTargetGroup.Standalone));
            if (scenes.Length == 0) throw new InvalidOperationException("No enabled scenes in Build Settings.");

            Directory.CreateDirectory(OutputDir);
            if (Directory.EnumerateFileSystemEntries(OutputDir).Any(e => !Path.GetFileName(e).StartsWith(".")))
                throw new InvalidOperationException("Output folder is not empty: " + OutputDir);

            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = Path.Combine(OutputDir, ExeName),
                target = BuildTarget.StandaloneWindows64,
                targetGroup = BuildTargetGroup.Standalone,
                options = BuildOptions.None,
            };
            log.AppendLine("Output: " + options.locationPathName);

            BuildReport report = BuildPipeline.BuildPlayer(options);
            var sum = report.summary;
            log.AppendLine("Result: " + sum.result);
            log.AppendLine("Platform: " + sum.platform);
            log.AppendLine("Errors: " + sum.totalErrors + "  Warnings: " + sum.totalWarnings);
            log.AppendLine("Size (bytes): " + sum.totalSize);
            log.AppendLine("Time: " + sum.totalTime);
            foreach (var step in report.steps)
                foreach (var m in step.messages)
                    if (m.type == LogType.Error || m.type == LogType.Exception)
                        log.AppendLine("ERROR [" + step.name + "] " + m.content);
        }
        catch (Exception ex)
        {
            log.AppendLine("Result: Exception");
            log.AppendLine(ex.ToString());
        }
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
        File.WriteAllText(LogPath, log.ToString());
        Debug.Log("[VGunWindowsBuild]\n" + log);
    }
}
