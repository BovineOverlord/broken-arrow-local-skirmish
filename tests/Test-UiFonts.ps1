$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '../src/LocalSkirmish.cs') -Raw
$start = $source.IndexOf('TMP_FontAsset MenuFont()')
$end = $source.IndexOf('RectTransform RT(', $start)
$method = $source.Substring($start, $end - $start)
$fixture = @"
using System;
class TMP_FontAsset {}
class Info { public int characterCount; }
class Text { public bool isActiveAndEnabled; public TMP_FontAsset font; public Info textInfo; }
static class TMP_Settings { public static TMP_FontAsset defaultFontAsset = new TMP_FontAsset(); }
static class Resources {
    internal static Text[] labels;
    public static T[] FindObjectsOfTypeAll<T>() { return (T[])(object)labels; }
}
public class FontChecks {
    TMP_FontAsset _font;
    $method
    public static void Run() {
        var checks = new FontChecks();
        var menu = new TMP_FontAsset();
        Resources.labels = new Text[] {
            new Text { font = new TMP_FontAsset(), textInfo = new Info {characterCount=8} },
            new Text { isActiveAndEnabled=true, font=new TMP_FontAsset(), textInfo=new Info() },
            new Text { isActiveAndEnabled=true, font=menu, textInfo=new Info {characterCount=2} }
        };
        if (checks.MenuFont()!=menu) throw new Exception("Expected the active menu label font");
        Resources.labels=Array.Empty<Text>();
        if (checks.MenuFont()!=TMP_Settings.defaultFontAsset) throw new Exception("Expected TextMeshPro default");
        checks._font=menu;
        if (checks.MenuFont()!=menu) throw new Exception("Cached font was lost on rebuild");
    }
}
"@
Add-Type -TypeDefinition $fixture
[FontChecks]::Run()
Write-Output 'Passed menu font selection, default font and rebuild checks.'
