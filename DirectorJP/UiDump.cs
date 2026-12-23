using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine.UIElements;

namespace DirectorJP;

// Research (/api/uitree): FM's UI tree written to BepInEx/DirectorJP/ui_tree.txt.
internal static class UiDump
{
    internal static void Write()
    {
        var sb = new StringBuilder();
        int docs = 0;
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<UIDocument>()))
        {
            VisualElement root = null;
            try { root = o.TryCast<UIDocument>()?.rootVisualElement; } catch { }
            if (root == null) continue;
            sb.AppendLine($"=== document {++docs}: {root.name}");
            Dump(root, sb, 0);
        }
        var file = Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", "ui_tree.txt");
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
        Plugin.Log.LogInfo($"UI tree written to {file}");
    }

    static void Dump(VisualElement e, StringBuilder sb, int depth)
    {
        if (e == null || depth > 40 || sb.Length > 8_000_000) return;
        string text = null;
        try { text = e.TryCast<TextElement>()?.text; } catch { }
        sb.Append(' ', depth * 2).Append(e.GetIl2CppType().Name).Append(" #").Append(e.name);
        if (!string.IsNullOrEmpty(text)) sb.Append(" \"").Append(text.Replace("\n", " ")).Append('"');
        sb.Append(" children=").Append(e.hierarchy.childCount).AppendLine();
        for (int i = 0; i < e.hierarchy.childCount; i++) Dump(e.hierarchy.ElementAt(i), sb, depth + 1);
    }
}
