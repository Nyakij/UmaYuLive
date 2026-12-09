using System;
using System.Collections;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>
/// Shared configuration manager between UmaYu desktop app and UmaYu Live Unity runtime.
/// Reads and persists runtime preferences from %APPDATA%\UmaYu\uma_yu_live.json,
/// provides helpers for screenshot paths, resolution scale, and folder exploration.
/// </summary>
public static class UmaYuSharedConfig
{
    private static string _screenshotDir;
    private static int _screenshotScale = 1;
    private static bool _initialized = false;

    public static string UmaYuAppDataDir
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "UmaYu");
        }
    }

    public static string ConfigFilePath
    {
        get
        {
            return Path.Combine(UmaYuAppDataDir, "uma_yu_live.json");
        }
    }

    public static string UnityUiDir
    {
        get
        {
            return Path.Combine(UmaYuAppDataDir, "unity_ui");
        }
    }

    public static string ScreenshotDir
    {
        get
        {
            EnsureInitialized();
            if (string.IsNullOrEmpty(_screenshotDir))
            {
                return GetDefaultScreenshotDir();
            }
            return _screenshotDir;
        }
        set
        {
            _screenshotDir = value;
        }
    }

    public static int ScreenshotScale
    {
        get
        {
            EnsureInitialized();
            return _screenshotScale;
        }
        set
        {
            _screenshotScale = Mathf.Clamp(value, 1, 4);
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        Reload();
    }

    public static void Reload()
    {
        _initialized = true;
        try
        {
            string path = ConfigFilePath;
            if (!File.Exists(path))
            {
                _screenshotDir = GetDefaultScreenshotDir();
                _screenshotScale = 1;
                return;
            }

            string jsonText = File.ReadAllText(path);
            var obj = JObject.Parse(jsonText);

            string dir = obj.Value<string>("screenshot_dir");
            if (!string.IsNullOrEmpty(dir))
            {
                _screenshotDir = dir;
            }
            else
            {
                _screenshotDir = GetDefaultScreenshotDir();
            }

            int scale = obj.Value<int?>("screenshot_scale") ?? 1;
            _screenshotScale = Mathf.Clamp(scale, 1, 4);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuSharedConfig] Failed to load config: " + ex.Message);
            _screenshotDir = GetDefaultScreenshotDir();
            _screenshotScale = 1;
        }
    }

    public static void Save()
    {
        try
        {
            string dir = UmaYuAppDataDir;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var obj = new JObject
            {
                ["screenshot_dir"] = ScreenshotDir,
                ["screenshot_scale"] = ScreenshotScale
            };

            File.WriteAllText(ConfigFilePath, obj.ToString());
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuSharedConfig] Failed to save config: " + ex.Message);
        }
    }

    public static string GetDefaultScreenshotDir()
    {
        try
        {
            string appParent = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return Path.Combine(appParent, "exports", "screenshots");
        }
        catch
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "UmaYuLive");
        }
    }

    public static string GenerateScreenshotPath()
    {
        string dir = ScreenshotDir;
        if (string.IsNullOrEmpty(dir)) dir = GetDefaultScreenshotDir();
        string fileName = $"UmaYuLive_{DateTime.Now:yyyyMMdd_HHmmss}.png";
        return Path.Combine(dir, fileName);
    }

    public static void OpenScreenshotFolder()
    {
        try
        {
            string dir = ScreenshotDir;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            System.Diagnostics.Process.Start("explorer.exe", dir);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuSharedConfig] Failed to open folder: " + ex.Message);
        }
    }

    public static IEnumerator CaptureScreenshotCoroutine(string path, int scale, Action<bool, string> onComplete = null)
    {
        yield return new WaitForEndOfFrame();

        Texture2D tex = null;
        try
        {
            tex = ScreenCapture.CaptureScreenshotAsTexture(scale);
            if (tex == null)
            {
                if (onComplete != null) onComplete(false, "ScreenCapture returned null texture");
                yield break;
            }

            byte[] png = ImageConversion.EncodeToPNG(tex);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(path, png);
            if (onComplete != null) onComplete(true, path);
        }
        catch (Exception ex)
        {
            if (onComplete != null) onComplete(false, ex.Message);
        }
        finally
        {
            if (tex != null)
            {
                UnityEngine.Object.Destroy(tex);
            }
        }
    }

    public static string SplashBgPath => Path.Combine(UnityUiDir, "splash.png");
    public static string LoadingBgPath => Path.Combine(UnityUiDir, "loading.png");
    public static string BootBgPath => Path.Combine(UnityUiDir, "boot.png");

    private static Sprite _cachedLoadingSprite;
    private static string _cachedLoadingPath;
    private static Sprite _cachedBootSprite;
    private static string _cachedBootPath;

    public static Sprite GetCustomLoadingSprite()
    {
        string path = LoadingBgPath;
        if (!File.Exists(path)) return null;

        if (_cachedLoadingSprite != null && _cachedLoadingPath == path)
        {
            return _cachedLoadingSprite;
        }

        Sprite sprite = LoadSpriteFromFile(path);
        if (sprite != null)
        {
            _cachedLoadingSprite = sprite;
            _cachedLoadingPath = path;
        }
        return sprite;
    }

    public static Sprite GetCustomBootSprite()
    {
        string path = BootBgPath;
        if (!File.Exists(path)) return null;

        if (_cachedBootSprite != null && _cachedBootPath == path)
        {
            return _cachedBootSprite;
        }

        Sprite sprite = LoadSpriteFromFile(path);
        if (sprite != null)
        {
            _cachedBootSprite = sprite;
            _cachedBootPath = path;
        }
        return sprite;
    }

    public static Texture2D LoadTextureFromFile(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;
        try
        {
            byte[] data = File.ReadAllBytes(filePath);
            Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (ImageConversion.LoadImage(tex, data))
            {
                tex.wrapMode = TextureWrapMode.Clamp;
                return tex;
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuSharedConfig] Failed to load image: " + ex.Message);
        }
        return null;
    }

    public static Sprite LoadSpriteFromFile(string filePath)
    {
        Texture2D tex = LoadTextureFromFile(filePath);
        if (tex == null) return null;
        return Sprite.Create(
            tex,
            new Rect(0, 0, tex.width, tex.height),
            new Vector2(0.5f, 0.5f),
            100.0f
        );
    }
}

