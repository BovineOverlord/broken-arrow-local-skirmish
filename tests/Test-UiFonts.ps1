$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '../src/LocalSkirmish.cs') -Raw
function Extract([string]$signature) {
    $start = $source.IndexOf($signature, [StringComparison]::Ordinal)
    if ($start -lt 0) { throw "Missing method: $signature" }
    $open = $source.IndexOf('{', $start)
    $depth = 0
    for ($i = $open; $i -lt $source.Length; $i++) {
        if ($source[$i] -eq '{') { $depth++ }
        if ($source[$i] -eq '}') { $depth-- }
        if ($depth -eq 0) { return $source.Substring($start, $i - $start + 1) }
    }
    throw "Unclosed method: $signature"
}
$methods = @('static bool IsUiFontUsable(', 'bool TryUiFont(', 'bool EnsureUiFont(') | ForEach-Object { Extract $_ }
$fixture = @'
using System;
using System.Collections.Generic;
namespace UiFontRegression {
enum FontStyle { Normal }
struct CharacterInfo { public int minX, maxX, minY, maxY; }
class Material { public object mainTexture = new object(); }
class Font {
    public string name = "fixture";
    public Material material = new Material();
    public bool MissingGlyph, EmptyGlyph, Throws, Destroyed;
    public bool HasCharacter(char c) { return !MissingGlyph && !Destroyed; }
    public void RequestCharactersInTexture(string s, int size, FontStyle style) {
        if (Throws) throw new Exception("Font atlas failed");
    }
    public bool GetCharacterInfo(char c, out CharacterInfo info, int size, FontStyle style) {
        info = new CharacterInfo { minX = 0, minY = 0, maxX = EmptyGlyph ? 0 : 8, maxY = 16 }; return true;
    }
    public static Dictionary<string, Func<Font>> OS = new Dictionary<string, Func<Font>>();
    public static Font CreateDynamicFontFromOSFont(string name, int size) {
        Resources.Calls.Add(name); return OS.ContainsKey(name) ? OS[name]() : null;
    }
}
static class Resources {
    public static Dictionary<string, Func<Font>> Builtin = new Dictionary<string, Func<Font>>();
    public static Font[] Loaded = new Font[0];
    public static List<string> Calls = new List<string>();
    public static T GetBuiltinResource<T>(string name) where T : class {
        Calls.Add(name); return Builtin.ContainsKey(name) ? Builtin[name]() as T : null;
    }
    public static T[] FindObjectsOfTypeAll<T>() where T : class { return Loaded as T[]; }
}
static class MelonLogger {
    public static int Errors, Warnings;
    public static void Msg(string s) {}
    public static void Warning(string s) { Warnings++; }
    public static void Error(string s) { Errors++; }
}
public class Tests {
    Font _font;
    static int checks;
    static void Check(bool pass, string message) {
        checks++; if (!pass) throw new Exception(message);
    }
    static void Reset() {
        Font.OS.Clear(); Resources.Builtin.Clear(); Resources.Calls.Clear();
        Resources.Loaded = new Font[0]; MelonLogger.Errors = MelonLogger.Warnings = 0;
    }
    public static int Run() {
        Reset(); var t = new Tests(); var good = new Font();
        Resources.Builtin["LegacyRuntime.ttf"] = () => good;
        Check(t.EnsureUiFont() && t._font == good, "Bundled font should work without Windows fonts");
        Check(Resources.Calls.Count == 1, "Do not try unnecessary fallbacks");
        Check(t.EnsureUiFont() && Resources.Calls.Count == 1, "Reuse valid cached font");

        Reset(); t = new Tests();
        Resources.Builtin["LegacyRuntime.ttf"] = () => { throw new Exception("Missing built-in resource"); };
        Resources.Builtin["Arial.ttf"] = () => good;
        Check(t.EnsureUiFont() && t._font == good, "Older Unity bundled font fallback");
        Check(MelonLogger.Warnings == 1, "Resource failure must be logged");

        Reset(); t = new Tests();
        Resources.Builtin["LegacyRuntime.ttf"] = () => new Font { material = null };
        Resources.Builtin["Arial.ttf"] = () => new Font { MissingGlyph = true };
        Font.OS["Arial"] = () => new Font { EmptyGlyph = true };
        Font.OS["Segoe UI"] = () => good;
        Check(t.EnsureUiFont() && t._font == good, "Reject non-null unusable fonts and reach Segoe UI");
        Check(MelonLogger.Warnings == 3, "Log invalid material, missing glyph and empty glyph");

        Reset(); t = new Tests();
        Font.OS["Arial"] = () => new Font { Throws = true };
        Font.OS["Segoe UI"] = () => new Font { material = new Material { mainTexture = null } };
        Resources.Loaded = new[] { new Font { MissingGlyph = true }, good };
        Check(t.EnsureUiFont() && t._font == good, "Use an already-loaded font after atlas/OS failure");

        Reset(); t = new Tests();
        Check(!t.EnsureUiFont() && t._font == null, "Total failure must reject panel creation");
        Check(MelonLogger.Errors == 1, "Total failure must emit an actionable error");
        Font.OS["Arial"] = () => good;
        Check(t.EnsureUiFont(), "A subsequent open must retry font loading");

        Reset(); t = new Tests { _font = new Font { Destroyed = true } };
        Font.OS["Arial"] = () => good;
        Check(t.EnsureUiFont() && t._font == good, "Replace a cached font lost during scene unload");
        return checks;
    }
'@
Add-Type -TypeDefinition ($fixture + "`n" + ($methods -join "`n") + "`n}}")
$count = [UiFontRegression.Tests]::Run()
$build = Extract 'void BuildUI('
if ($build.IndexOf('if (!EnsureUiFont()) return;') -lt 0 -or
    $build.IndexOf('if (!EnsureUiFont()) return;') -gt $build.IndexOf('_root = new GameObject')) {
    throw 'Font failure must stop BuildUI before controls are created.'
}
Write-Output "Passed $count font fallback checks and the panel-creation guard check. Native rendering still requires an in-game check."
