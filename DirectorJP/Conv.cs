using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SI.Core;
using InteropReference = SI.Interop.InteropReference;

namespace DirectorJP;

// A reference to a game object (club, team, person...). Keeps the live object so it can be queried further.
internal sealed class RefBox
{
    internal string Type;
    internal string Identity;
    internal InteropReference Ref;
    public override string ToString() => $"{Type}[{Identity}]";
}

// Converts the game's TypedValues into plain managed values:
// string, double, bool, List<object>, Dictionary<string, object> (FourCC keys), RefBox, or null.
internal static class Conv
{
    // A focus's filter list: plain strings, or (FM restarted) one object an entry, its text under Strn
    internal static string FilterText(object list, int take = int.MaxValue)
        => list is System.Collections.Generic.List<object> l
            ? string.Join("、", System.Linq.Enumerable.Take(System.Linq.Enumerable.Where(System.Linq.Enumerable.Select(l,
                e => e is System.Collections.Generic.Dictionary<string, object> d ? (d.TryGetValue("Strn", out var t) ? t as string : null) : e?.ToString()),
                x => !string.IsNullOrEmpty(x)), take))
            : null;

    internal static uint FourCC(string s)
    {
        var b = Encoding.ASCII.GetBytes(s.PadRight(4).Substring(0, 4));
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    internal static string FourCCName(uint id)
    {
        var b = BitConverter.GetBytes(id);
        Array.Reverse(b);
        foreach (var c in b) if (c < 0x20 || c > 0x7e) return id.ToString("X8");
        return Encoding.ASCII.GetString(b);
    }

    internal static string Clean(string s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        try
        {
            if (SI.Translation.EmbeddedDataUtilities.ContainsEmbeddedData(s))
                s = SI.Translation.EmbeddedDataUtilities.RemoveEmbeddedData(s);
        }
        catch { }
        return s.Replace("​", "");
    }

    internal static object ToObject(TypedValue v, int depth = 0)
    {
        if (v == null || v.IsNull) return null;
        var obj = v.Get();
        var tname = v.DataType?.Name ?? "?";
        if (tname == "NullReference" || obj == null) return null;
        switch (tname)
        {
            case "String": return Clean(obj?.ToString());
            case "Boolean": return v.ToString().EndsWith("True");
            case "DynamicNumber":
                {
                    var s = Tail(v.ToString());
                    return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : s;
                }
        }
        if (depth > 8) return "…";
        var list = obj?.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
        if (list != null)
        {
            var res = new List<object>(list.Count);
            for (int i = 0; i < list.Count; i++) res.Add(ToObject(list[i], depth + 1));
            return res;
        }
        var rec = obj?.TryCast<Record>();
        if (rec != null)
        {
            var res = new Dictionary<string, object>();
            foreach (var kv in rec) res[FourCCName(kv.Key)] = ToObject(kv.Value, depth + 1);
            return res;
        }
        var r = obj?.TryCast<InteropReference>();
        if (r != null)
        {
            string ident = "";
            try { ident = r.GetPersistentIdentity(); } catch { }
            return new RefBox { Type = tname, Identity = ident, Ref = r };
        }
        return Clean(Tail(v.ToString()));
    }

    static string Tail(string s)
    {
        s ??= "";
        int comma = s.IndexOf(", ", StringComparison.Ordinal);
        return s.StartsWith("SI.Core.") && comma > 0 ? s.Substring(comma + 2) : s;
    }

    // For JSON: RefBox becomes its text form, the rest passes through.
    internal static object Jsonable(object o) => o switch
    {
        null => null,
        RefBox rb => rb.ToString(),
        List<object> l => l.ConvertAll(Jsonable),
        Dictionary<string, object> d => MapValues(d),
        _ => o,
    };

    static Dictionary<string, object> MapValues(Dictionary<string, object> d)
    {
        var res = new Dictionary<string, object>(d.Count);
        foreach (var kv in d) res[kv.Key] = Jsonable(kv.Value);
        return res;
    }
}
