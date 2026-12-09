using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// Command-line build entry for the UmaYuLive fork.
/// Usage (batch mode):
/// Unity.exe -batchmode -quit -projectPath &lt;fork&gt; -executeMethod UmaYuLiveBuildScript.BuildWindows64 -buildOutput &lt;folder&gt; -logFile &lt;log&gt;
/// </summary>
public static class UmaYuLiveBuildScript
{
    /// <summary>Builds the Version2 + LiveScene player for Windows x64 (IL2CPP per project settings).</summary>
    public static void BuildWindows64()
    {
        AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
        string output = GetArgument("-buildOutput");
        if (string.IsNullOrEmpty(output))
        {
            output = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.dataPath), "..", "UmaYuLiveBuild"));
        }
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);

        string[] scenes = { "Assets/Scenes/Version2.unity", "Assets/Scenes/LiveScene.unity" };
        BuildPlayerOptions options = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = Path.Combine(output, "UmaYuLive.exe"),
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.None
        };

        Debug.Log($"[UmaYuLiveBuild] Building {scenes.Length} scenes -> {options.locationPathName}");
        BuildReport report = BuildPipeline.BuildPlayer(options);
        BuildSummary summary = report.summary;

        if (summary.result == BuildResult.Succeeded)
        {
            Debug.Log($"[UmaYuLiveBuild] Succeeded: {summary.totalSize} bytes, {summary.totalTime.TotalSeconds:F0}s -> {options.locationPathName}");
        }
        else
        {
            Debug.LogError($"[UmaYuLiveBuild] Failed: result={summary.result}, errors={summary.totalErrors}");
            EditorApplication.Exit(1);
        }
    }

    private static string GetArgument(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }
}
