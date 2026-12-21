namespace StationeersIC10Editor;

using System;
using System.Collections.Generic;

using BepInEx;
using BepInEx.Configuration;

using HarmonyLib;

[BepInPlugin(ThisModInfo.ModID, ThisModInfo.AssemblyName, ThisModInfo.Version)]
public class IC10EditorPlugin : BaseUnityPlugin
{
    public const string PluginGuid = ThisModInfo.ModID;
    public const string PluginName = ThisModInfo.AssemblyName;
    public const string PluginVersion = ThisModInfo.Version;
    private Harmony _harmony;

    public static ConfigEntry<bool> PauseOnOpen;
    public static ConfigEntry<bool> VimBindings;
    public static ConfigEntry<bool> EnforceLineLengthLimit;
    public static ConfigEntry<bool> EnforceLineLimit;
    public static ConfigEntry<bool> EnforceByteLimit;
    public static ConfigEntry<bool> EnableAutoComplete;
    public static ConfigEntry<bool> ArgumentHints;
    public static ConfigEntry<int> IndentWidth;
    public static ConfigEntry<float> ScaleFactor;
    public static ConfigEntry<float> TooltipDelay;
    public static ConfigEntry<int> LineSpacingOffset;
    public static ConfigEntry<bool> CollapseOnGameWindow;
    public static ConfigEntry<bool> RelativeLineNumbers;
    public static ConfigEntry<bool> RestoreSelectedHousing;
    public static ConfigEntry<string> PathSeparator;
    public static ConfigEntry<bool> Minify;
    public static ConfigEntry<int> Highscore;
    public static ConfigEntry<string> EggData;

    public static Dictionary<string, ConfigEntry<string>> Colors = new();
    public static IC10EditorPlugin Instance { get; private set; }

    public static Dictionary<string, string> ColorDefaults = new()
    {
        { "Default", "#FFFFFFFF" },
        { "Error", "#FF0000FF" },
        { "Warning", "#FF8F00FF" },
        { "Comment", "#808080FF" },
        { "LineNumber", "#808080FF" },
        { "Selection", "#1A44B0FF" },
        { "Number", "#20B2AAFF" },
        { "Instruction", "#FFFF00FF" },
        { "Device", "#00FF00FF" },
        { "LogicType", "#FF8000FF" },
        { "Register", "#0080FFFF" },
        { "BasicEnum", "#20B2AAFF" },
        { "Define", "#20B2AAFF" },
        { "Alias", "#4D4DCCFF" },
        { "Label", "#A128C1FF" },
    };

    private void BindAllConfigs()
    {
        VimBindings = Config.Bind(
            "General",
            "Enable VIM bindings (experimental!)",
            false,
            "Enable VIM bindings"
        );
        EnforceLineLengthLimit = Config.Bind(
            "General",
            "enforce_line_length_limit",
            true,
            "Enforce the 90 characters line limit"
        );
        EnforceLineLimit = Config.Bind(
            "General",
            "Enforce 128 line limit",
            true,
            "Enforce the 128 line limit of IC10 programs"
        );
        EnforceByteLimit = Config.Bind(
            "General",
            "Enforce 4KB size limit",
            true,
            "Enforce the 4KB byte size of IC10 programs"
        );
        PauseOnOpen = Config.Bind(
            "General",
            "Pause game when IC10 editor is open",
            true,
            "Pause the game when the IC10 editor window is open"
        );
        ScaleFactor = Config.Bind(
            "General",
            "UI Scale Factor",
            1.0f,
            "Scale factor for the IC10 editor UI"
        );
        LineSpacingOffset = Config.Bind(
            "General",
            "Line Spacing Offset",
            0,
            "Integer to increase/decrease line spacing"
        );
        TooltipDelay = Config.Bind(
            "General",
            "Tooltip Delay",
            100f,
            "Delay in seconds before tooltips are shown"
        );
        EnableAutoComplete = Config.Bind(
            "General",
            "Autocompletion",
            true,
            "Enable autocompletion/suggestions (trigger with Tab key)"
        );
        ArgumentHints = Config.Bind(
            "General",
            "Argument Hints",
            true,
            "Show missing instruction arguments as a dimmed preview behind the line"
        );
        IndentWidth = Config.Bind(
            "General",
            "Indent Width",
            2,
            "The number of spaces to add per indentation level"
        );
        CollapseOnGameWindow = Config.Bind(
            "General",
            "CollapseOnGameWindow",
            true,
            "Automatically collapse the IC10 editor when Stationpedia or other game windows are opened"
        );
        RelativeLineNumbers = Config.Bind(
            "General",
            "RelativeLineNumbers",
            false,
            "Show relative line numbers"
        );
        RestoreSelectedHousing = Config.Bind(
            "General",
            "RestoreSelectedHousing_new",
            false,
            "Patch the game code to restore the last selected housing on the computer on load/network changes"
        );
        Minify = Config.Bind(
            "General",
            "Minify",
            false,
            "Minify code on export (removes comments, defines, aliases, labels and whitespaces)"
        );
        PathSeparator = Config.Bind(
            "General",
            "PathSeparator",
            "|",
            "Path separator character to manage folders without changing the file location on disk\nOnly change this if you need to and really know what you are doing\nThis does NOT rename scripts automatically to reflect the path separator change"
        );
        foreach (var kv in ColorDefaults)
        {
            Colors[kv.Key] = Config.Bind(
                "Colors",
                kv.Key,
                kv.Value
            );
        }

        LoadColorConfig();
        Config.ConfigReloaded += (_, e) =>
        {
            try
            {
                LoadColorConfig();
            }
            catch (Exception ex)
            {
                L.Error($"Error applying color scheme: {ex}");
            }
        };
    }

    public static void LoadColorConfig()
    {
        bool hasColorChanged = false;
        foreach (var kv in ColorDefaults)
        {
            if (Colors.TryGetValue(kv.Key, out var colorConfig))
            {
                // use reflection to set the static color fields in IC10CodeFormatter
                var name = "Color" + kv.Key;
                var fieldType = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public;
                var colorField = typeof(ICodeFormatter).GetField(name, fieldType);
                if (colorField == null)
                    colorField = typeof(IC10.IC10CodeFormatter).GetField(name, fieldType);

                if (colorField == null)
                {
                    L.Error($"Could not find color field for {kv.Key}");
                    continue;
                }
                var oldColor = (uint)colorField.GetValue(null);
                var newValue = ICodeFormatter.ColorFromHTML(colorConfig.Value);
                if (oldColor != newValue)
                {
                    colorField.SetValue(null, newValue);
                    hasColorChanged = true;
                    L.Info($"Color for {kv.Key} changed to {colorConfig.Value}");
                }
            }
        }
        if (hasColorChanged)
        {
            foreach (var editor in IC10EditorPatches.AllEditors)
                foreach (var tab in editor.Tabs)
                    tab[0].CodeFormatter.ResetCode(tab[0].Code);
        }
    }



    private void Awake()
    {
        try
        {
            L.SetLogger(this.Logger);
            L.Info($"Awake {ThisModInfo.Info}");
            Instance = this;
            BindAllConfigs();

            _harmony = new Harmony(ThisModInfo.ModID);
            _harmony.PatchAll();

            CodeFormatters.RegisterFormatter("Plain", typeof(PlainTextFormatter));
            CodeFormatters.RegisterFormatter("IC10", typeof(IC10.IC10CodeFormatter), true);
            CodeFormatters.RegisterFormatter("Markdown", typeof(SimpleMarkdownFormatter));

            FossilVCS.Init().Forget();
        }
        catch (Exception ex)
        {
            L.Error($"Error during init of {ThisModInfo.Info}: {ex}");
        }
    }

    // Bound on first use, so the entries only show up once the egg was found
    public static void BindEggConfig()
    {
        if (EggData != null)
            return;
        Highscore = Instance.Config.Bind(
            "General",
            "Highscore",
            0,
            "Your current highscore (don't touch this, this is fine)"
        );
        EggData = Instance.Config.Bind(
            "General",
            "egg",
            "",
            "This is fine."
        );
    }

    private void OnDestroy()
    {
        IC10.IC10CodeFormatter.CloseEgg();
        EggAudio.Shutdown();
#if DEBUG
        if (!ModUtils.IsLoadedByScriptEngine(typeof(IC10EditorPlugin)))
            return;

        L.Info($"OnDestroy of ${ThisModInfo.Info}, cleaning up patches");
        IC10EditorPatches.Cleanup();
        _harmony.UnpatchSelf();
#endif
    }
}
