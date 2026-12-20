// Build pipeline for publishing Puzzle Match Kit as a Telegram Mini App (WebGL).

using System;
using System.IO;
using System.Linq;

using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace GameVanilla.Editor
{
    /// <summary>
    /// Builds the game for WebGL with the Telegram Mini App template.
    /// Can be launched from the menu (Tools > Puzzle Match Kit > Build WebGL for Telegram)
    /// or from the command line in batch mode:
    ///   Unity.exe -batchmode -quit -projectPath "..." -executeMethod GameVanilla.Editor.TelegramWebGLBuilder.BuildFromCommandLine -logFile Build/webgl-build.log
    /// </summary>
    public static class TelegramWebGLBuilder
    {
        public const string TemplateName = "Telegram";
        public const string OutputFolder = "Build/WebGL";
        public const string LogPrefix = "[TelegramWebGL]";

        [MenuItem("Tools/Puzzle Match Kit/Build WebGL for Telegram", false, 20)]
        public static void BuildFromMenu()
        {
            var summary = Build();
            if (summary.result == BuildResult.Succeeded)
            {
                EditorUtility.RevealInFinder(Path.GetFullPath(OutputFolder));
            }
        }

        /// <summary>
        /// Entry point for -executeMethod. Exits the editor with a non-zero code when the build fails.
        /// </summary>
        public static void BuildFromCommandLine()
        {
            var exitCode = 1;
            try
            {
                var summary = Build();
                exitCode = summary.result == BuildResult.Succeeded ? 0 : 1;
            }
            catch (Exception e)
            {
                Debug.LogError(LogPrefix + " Build threw an exception: " + e);
            }
            finally
            {
                EditorApplication.Exit(exitCode);
            }
        }

        public static BuildSummary Build()
        {
            var templatePath = Path.Combine(Application.dataPath, "WebGLTemplates", TemplateName);
            if (!File.Exists(Path.Combine(templatePath, "index.html")))
            {
                throw new FileNotFoundException("Telegram WebGL template is missing.", templatePath);
            }

            Debug.Log(LogPrefix + " Switching active build target to WebGL...");
            if (!EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.WebGL, BuildTarget.WebGL))
            {
                Debug.LogWarning(LogPrefix + " SwitchActiveBuildTarget returned false; the WebGL module may be missing.");
            }

            ApplyTelegramSettings();

            var scenes = EditorBuildSettings.scenes
                .Where(s => s.enabled && !string.IsNullOrEmpty(s.path))
                .Select(s => s.path)
                .ToArray();
            if (scenes.Length == 0)
            {
                throw new InvalidOperationException("No enabled scenes found in EditorBuildSettings.");
            }

            var outputPath = Path.GetFullPath(OutputFolder);
            var buildDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(buildDir) && !Directory.Exists(buildDir))
            {
                Directory.CreateDirectory(buildDir);
            }

            Debug.Log(LogPrefix + " Building " + scenes.Length + " scene(s) to " + outputPath);
            var options = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = outputPath,
                target = BuildTarget.WebGL,
                options = BuildOptions.None
            };

            var report = BuildPipeline.BuildPlayer(options);
            var summary = report.summary;

            Debug.Log(string.Format("{0} Result: {1} | Errors: {2} | Warnings: {3} | Size: {4:N1} MB | Time: {5}",
                LogPrefix, summary.result, summary.totalErrors, summary.totalWarnings,
                summary.totalSize / (1024f * 1024f), summary.totalTime));

            if (summary.result != BuildResult.Succeeded)
            {
                foreach (var step in report.steps)
                {
                    foreach (var message in step.messages)
                    {
                        if (message.type == LogType.Error || message.type == LogType.Exception || message.type == LogType.Assert)
                        {
                            Debug.LogError(string.Format("{0} [{1}] {2}", LogPrefix, step.name, message.content));
                        }
                    }
                }
            }

            return summary;
        }

        /// <summary>
        /// Applies Player settings required for hosting the build in Telegram (any static HTTPS host).
        /// </summary>
        public static void ApplyTelegramSettings()
        {
            PlayerSettings.WebGL.template = "PROJECT:" + TemplateName;
            // Gzip + in-browser decompression fallback: works on any static hosting/CDN
            // regardless of whether it sends Content-Encoding headers for .gz files.
            PlayerSettings.WebGL.compressionFormat = WebGLCompressionFormat.Gzip;
            PlayerSettings.WebGL.decompressionFallback = true;
            PlayerSettings.WebGL.nameFilesAsHashes = false;
            PlayerSettings.WebGL.dataCaching = false;
            // Telegram WebViews do not always provide SharedArrayBuffer/COOP+COEP headers.
            PlayerSettings.WebGL.threadsSupport = false;
            AssetDatabase.SaveAssets();
            Debug.Log(LogPrefix + " Applied WebGL settings: template=" + PlayerSettings.WebGL.template +
                      ", compression=" + PlayerSettings.WebGL.compressionFormat +
                      ", decompressionFallback=" + PlayerSettings.WebGL.decompressionFallback);
        }
    }
}
