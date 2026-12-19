namespace StationeersIC10Editor;

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

using HarmonyLib;

using ImGuiNET;

using UnityEngine;

/// <summary>
/// Rasterizes native-resolution ImGui fonts for the IC10 editor so text remains crisp at any UI scale.
/// Stationeers uploads its ImGui font atlas with <c>FilterMode.Point</c> and a single 24 px base font,
/// so scaling via <c>FontGlobalScale</c> or <c>SetWindowFontScale</c> causes jagged nearest-neighbor artifacts.
/// This class appends reusable font slots to the existing atlas without clearing or disturbing vanilla
/// fonts or fonts added by other mods, and resizes them in place when <see cref="Settings.Scale"/> changes.
/// </summary>
public static class EditorFonts
{
    private const float MinBakedPx = 8f;
    private const float MaxBakedPx = 64f;
    private const float IconScaleMultiplier = 1.4f;
    private const float ResizeDebounceSec = 0.35f;

    // Permanently pinned glyph range tables for ImGui's native ImFontConfig.GlyphRanges pointers.
    private static readonly ushort[] EditorGlyphRanges =
    [
        0x0020, 0x00FF, // Basic Latin + Latin-1 Supplement
        0x0100, 0x024F, // Latin Extended-A/B
        0x0370, 0x04FF, // Greek + Cyrillic
        0x2000, 0x206F, // General Punctuation (–, —, …, quotes, bullets)
        0x2190, 0x22FF, // Arrows + Mathematical Operators
        0x2500, 0x25FF, // Box Drawing + Geometric Shapes
        0
    ];

    private static readonly ushort[] IconGlyphRanges =
    [
        0x27F2, 0x27F3, // ⟲ (Undo), ⟳ (Redo)
        0
    ];

    private static bool _glyphRangesPinned;
    private static GCHandle _editorRangesPin;
    private static GCHandle _iconRangesPin;

    private static int _editorFontIdx = -1;
    private static int _editorConfigIdx = -1;
    private static int _iconFontIdx = -1;
    private static int _iconConfigIdx = -1;
    private static int _expectedFontCount;

    private static float _baseSizePx = 24f;
    private static float _iconBaseSizePx = 18f;
    private static float _bakedEditorPx;
    private static float _bakedIconPx;

    private static bool _hasAttemptedInitialBake;
    private static float _pendingEditorPx = -1f;
    private static float _pendingSince;
    private static float _failedForPx = -1f;

    private static bool _tmMethodsResolved;
    private static MethodInfo _tmShutdownMethod;
    private static MethodInfo _tmInitializeMethod;

    public static int Revision { get; private set; }
    public static bool IsReady => _editorFontIdx >= 0 && _bakedEditorPx > 0f;
    public static float BakedEditorPx => _bakedEditorPx;

    public static bool TryGetEditorFont(out ImFontPtr font, out float residualScale)
    {
        font = default;
        residualScale = Settings.Scale;

        if (!IsReady)
            return false;

        var fonts = ImGui.GetIO().Fonts.Fonts;
        if (_editorFontIdx < 0 || _editorFontIdx >= fonts.Size)
            return false;

        var candidate = fonts[_editorFontIdx];
        if (!candidate.IsLoaded())
            return false;

        font = candidate;

        var desiredPx = _baseSizePx * Settings.Scale;
        var targetBakedPx = ComputeTargetBakedPx(desiredPx);

        // Render at exact 1:1 native pixels once the baked size matches the target (no Point-filter distortion).
        // While debouncing live config edits or above MaxBakedPx, apply the residual ratio smoothly.
        if (Mathf.Approximately(targetBakedPx, _bakedEditorPx) && desiredPx <= MaxBakedPx + 0.5f)
            residualScale = 1.0f;
        else
            residualScale = desiredPx / _bakedEditorPx;

        return true;
    }

    public static ImFontPtr GetEditorFontOrDefault()
    {
        if (TryGetEditorFont(out var font, out _))
            return font;
        return ImGui.GetIO().Fonts.Fonts[0];
    }

    public static bool TryGetIconFont(out ImFontPtr font, out float windowFontScale)
    {
        font = default;
        windowFontScale = IconScaleMultiplier;

        if (_iconFontIdx >= 0 && _bakedIconPx > 0f)
        {
            var fonts = ImGui.GetIO().Fonts.Fonts;
            if (_iconFontIdx < fonts.Size)
            {
                var candidate = fonts[_iconFontIdx];
                if (candidate.IsLoaded())
                {
                    font = candidate;
                    var desiredIconPx = _iconBaseSizePx * IconScaleMultiplier * Settings.Scale;
                    var targetIconPx = ComputeTargetBakedPx(desiredIconPx);
                    windowFontScale = Mathf.Approximately(targetIconPx, _bakedIconPx) && desiredIconPx <= MaxBakedPx + 0.5f
                        ? 1.0f
                        : desiredIconPx / _bakedIconPx;
                    return true;
                }
            }
        }

        // Fallback if 3270-Regular.ttf was unavailable: compensate if FontGlobalScale is 1.0 from native editor font.
        if (TryGetEditorFont(out _, out var editorResidualScale) && editorResidualScale > 0f)
            windowFontScale = IconScaleMultiplier * (Settings.Scale / editorResidualScale);

        return false;
    }

    internal static void EnsureBakedInGame(ImGuiIOPtr io, object textureManager)
    {
        if (textureManager == null || IC10EditorPlugin.ScaleFactor == null)
            return;

        if (io.Fonts.Locked)
            return;

        var currentCount = io.Fonts.Fonts.Size;
        if (currentCount == 0)
            return;

        // Detect atlas teardown/rebuild by Stationeers (e.g., ImGuiManager disable/enable).
        if (_editorFontIdx >= 0 && (
            currentCount < _expectedFontCount
            || _editorFontIdx >= currentCount
            || _editorConfigIdx >= io.Fonts.ConfigData.Size))
        {
            ResetState();
        }

        var basePx = io.Fonts.Fonts[0].FontSize > 0f ? io.Fonts.Fonts[0].FontSize : 24f;
        var iconBasePx = currentCount > 1 && io.Fonts.Fonts[1].FontSize > 0f ? io.Fonts.Fonts[1].FontSize : 18f;
        var scale = Settings.Scale;

        var targetEditorPx = ComputeTargetBakedPx(basePx * scale);
        var targetIconPx = ComputeTargetBakedPx(iconBasePx * IconScaleMultiplier * scale);

        if (_editorFontIdx >= 0
            && Mathf.Approximately(targetEditorPx, _bakedEditorPx)
            && (_iconFontIdx < 0 || Mathf.Approximately(targetIconPx, _bakedIconPx)))
        {
            _pendingEditorPx = -1f;
            return;
        }

        if (Mathf.Approximately(_failedForPx, targetEditorPx))
            return;

        // Bake immediately on first startup; debounce live edits in the Config UI so typing a number
        // does not trigger repeated full atlas rebuilds.
        if (_hasAttemptedInitialBake)
        {
            var now = Time.realtimeSinceStartup;
            if (!Mathf.Approximately(_pendingEditorPx, targetEditorPx))
            {
                _pendingEditorPx = targetEditorPx;
                _pendingSince = now;
                return;
            }

            if (now - _pendingSince < ResizeDebounceSec)
                return;
        }

        _hasAttemptedInitialBake = true;
        _pendingEditorPx = -1f;

        try
        {
            EnsureGlyphRangesPinned();

            if (_editorFontIdx < 0)
            {
                var editorPath = ResolveStationeersFontPath("RobotoMono-Regular.ttf");
                if (string.IsNullOrEmpty(editorPath))
                {
                    _failedForPx = targetEditorPx;
                    L.Warning("Could not find RobotoMono-Regular.ttf in StreamingAssets/Fonts; using scaled default font.");
                    return;
                }

                if (!AppendPixelSnappedFont(io, editorPath, targetEditorPx, EditorGlyphRanges, out var editorFontIdx, out var editorCfgIdx))
                {
                    _failedForPx = targetEditorPx;
                    return;
                }

                var iconFontIdx = -1;
                var iconCfgIdx = -1;
                var iconPath = ResolveStationeersFontPath("3270-Regular.ttf");
                if (!string.IsNullOrEmpty(iconPath))
                    AppendPixelSnappedFont(io, iconPath, targetIconPx, IconGlyphRanges, out iconFontIdx, out iconCfgIdx);

                if (!io.Fonts.Build())
                {
                    ResetState();
                    _failedForPx = targetEditorPx;
                    L.Warning("ImGui font atlas rebuild failed; using scaled default font.");
                    return;
                }

                ReuploadUnityAtlasTexture(io, textureManager);

                _editorFontIdx = editorFontIdx;
                _editorConfigIdx = editorCfgIdx;
                _iconFontIdx = iconFontIdx;
                _iconConfigIdx = iconCfgIdx;
                _expectedFontCount = io.Fonts.Fonts.Size;
                _baseSizePx = basePx;
                _iconBaseSizePx = iconBasePx;
                _bakedEditorPx = targetEditorPx;
                _bakedIconPx = iconFontIdx >= 0 ? targetIconPx : 0f;
                _failedForPx = -1f;
                Revision++;

                L.Info($"Baked native IC10 editor font at {_bakedEditorPx:F0}px (atlas fonts: {_expectedFontCount}).");
            }
            else
            {
                // Resize our existing ConfigData entries in place so repeated scale changes never bloat the atlas.
                var prevEditorPx = io.Fonts.ConfigData[_editorConfigIdx].SizePixels;
                var hasIconCfg = _iconConfigIdx >= 0 && _iconConfigIdx < io.Fonts.ConfigData.Size;
                var prevIconPx = hasIconCfg ? io.Fonts.ConfigData[_iconConfigIdx].SizePixels : 0f;

                io.Fonts.ConfigData[_editorConfigIdx].SizePixels = targetEditorPx;
                if (hasIconCfg)
                    io.Fonts.ConfigData[_iconConfigIdx].SizePixels = targetIconPx;

                if (!io.Fonts.Build())
                {
                    io.Fonts.ConfigData[_editorConfigIdx].SizePixels = prevEditorPx;
                    if (hasIconCfg)
                        io.Fonts.ConfigData[_iconConfigIdx].SizePixels = prevIconPx;
                    _failedForPx = targetEditorPx;
                    L.Warning($"ImGui font atlas resize to {targetEditorPx:F0}px failed.");
                    return;
                }

                ReuploadUnityAtlasTexture(io, textureManager);

                _baseSizePx = basePx;
                _iconBaseSizePx = iconBasePx;
                _bakedEditorPx = targetEditorPx;
                _bakedIconPx = _iconFontIdx >= 0 ? targetIconPx : 0f;
                _failedForPx = -1f;
                Revision++;

                L.Info($"Re-baked native IC10 editor font at {_bakedEditorPx:F0}px.");
            }
        }
        catch (Exception ex)
        {
            _failedForPx = targetEditorPx;
            L.Warning($"Failed to bake native ImGui font (using scaled fallback): {ex.Message}");
        }
    }

    private static float ComputeTargetBakedPx(float rawPx)
    {
        return Mathf.Clamp(Mathf.Round(rawPx), MinBakedPx, MaxBakedPx);
    }

    private static void EnsureGlyphRangesPinned()
    {
        if (_glyphRangesPinned)
            return;

        _editorRangesPin = GCHandle.Alloc(EditorGlyphRanges, GCHandleType.Pinned);
        _iconRangesPin = GCHandle.Alloc(IconGlyphRanges, GCHandleType.Pinned);
        _glyphRangesPinned = true;
    }

    private static unsafe bool AppendPixelSnappedFont(
        ImGuiIOPtr io,
        string ttfPath,
        float sizePx,
        ushort[] glyphRanges,
        out int fontIdx,
        out int configIdx)
    {
        fontIdx = -1;
        configIdx = -1;

        var startFonts = io.Fonts.Fonts.Size;
        var startConfigs = io.Fonts.ConfigData.Size;

        var cfgNative = ImGuiNative.ImFontConfig_ImFontConfig();
        try
        {
            var cfg = new ImFontConfigPtr(cfgNative);
            // Under Stationeers' FilterMode.Point atlas, 1x oversampling + PixelSnapH produces
            // uniform pixel-aligned stems and exact integer monospace character advances.
            cfg.OversampleH = 1;
            cfg.OversampleV = 1;
            cfg.PixelSnapH = true;

            io.Fonts.AddFontFromFileTTF(ttfPath, sizePx, cfg, ref glyphRanges[0]);
        }
        finally
        {
            ImGuiNative.ImFontConfig_destroy(cfgNative);
        }

        if (io.Fonts.Fonts.Size <= startFonts || io.Fonts.ConfigData.Size <= startConfigs)
            return false;

        fontIdx = startFonts;
        configIdx = startConfigs;
        return true;
    }

    private static string ResolveStationeersFontPath(string fileName)
    {
        var streamingAssets = Application.streamingAssetsPath;
        if (string.IsNullOrEmpty(streamingAssets))
            return null;

        var fullPath = Path.Combine(Path.Combine(streamingAssets, "Fonts"), fileName);
        return File.Exists(fullPath) ? fullPath : null;
    }

    private static void ReuploadUnityAtlasTexture(ImGuiIOPtr io, object textureManager)
    {
        if (!_tmMethodsResolved)
        {
            var tmType = textureManager.GetType();
            _tmShutdownMethod = AccessTools.Method(tmType, "Shutdown", Type.EmptyTypes);
            _tmInitializeMethod = AccessTools.Method(tmType, "Initialize", [typeof(ImGuiIOPtr)]);
            _tmMethodsResolved = true;
        }

        if (_tmShutdownMethod == null || _tmInitializeMethod == null)
            throw new MissingMethodException("TextureManager.Shutdown / Initialize(ImGuiIOPtr) not found.");

        _tmShutdownMethod.Invoke(textureManager, null);
        _tmInitializeMethod.Invoke(textureManager, [io]);
    }

    private static void ResetState()
    {
        _editorFontIdx = -1;
        _editorConfigIdx = -1;
        _iconFontIdx = -1;
        _iconConfigIdx = -1;
        _expectedFontCount = 0;
        _bakedEditorPx = 0f;
        _bakedIconPx = 0f;
        _failedForPx = -1f;
        _pendingEditorPx = -1f;
    }
}

[HarmonyPatch]
internal static class EditorFontAtlasPatch
{
    private static MethodBase _target;

    private static bool Prepare()
    {
        var tmType = AccessTools.TypeByName("ImGuiNET.Unity.TextureManager");
        if (tmType == null)
            return false;

        _target = AccessTools.Method(tmType, "PrepareFrame", [typeof(ImGuiIOPtr)]);
        return _target != null;
    }

    private static MethodBase TargetMethod() => _target;

    [HarmonyPrefix]
    private static void Prefix(object __instance, ImGuiIOPtr io)
    {
        EditorFonts.EnsureBakedInGame(io, __instance);
    }
}
