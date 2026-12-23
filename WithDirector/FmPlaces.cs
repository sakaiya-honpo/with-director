using System.Diagnostics;
using System.Text;

namespace WithDirector;

// Where FM keeps its transfer offers: the place moves with every FM build and every start, so the object is looked for by
// its class name. Read only.
internal static class FmPlaces
{
    const string ManagerClass = ".?AVTRANSFER_MANAGER@@";

    internal static (ulong Start, ulong End)? Plugin()
    {
        try
        {
            if (Process.GetProcessesByName("fm").FirstOrDefault() is not { } fm) return null;
            foreach (ProcessModule module in fm.Modules)
                if (string.Equals(module.ModuleName, "game_plugin.dll", StringComparison.OrdinalIgnoreCase))
                    return ((ulong)(long)module.BaseAddress, (ulong)(long)module.BaseAddress + (ulong)module.ModuleMemorySize);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        return null;
    }

    // Objects of FM's TRANSFER_MANAGER class, found by the class name in the plugin's type information:
    // type descriptor (name at +0x10) ← locator (signature 1, offset 0, descriptor at +12, itself at +20, as offsets from
    // the module) ← the word before the class's function table ← the object's first word
    internal static List<ulong> TransferManagers()
    {
        var objects = new List<ulong>();
        if (!Mem.Attach() || Plugin() is not { } plugin) return objects;
        List<ulong> InPlugin(byte[] pattern) => Mem.Find(pattern, plugin.Start, plugin.End, writable: false, limit: 4096);
        foreach (ulong name in InPlugin(Encoding.ASCII.GetBytes(ManagerClass + "\0")))
        {
            uint descriptor = (uint)(name - 0x10 - plugin.Start);
            foreach (ulong hit in InPlugin(BitConverter.GetBytes(descriptor)))
            {
                ulong locator = hit - 12;
                if (locator % 4 != 0 || Mem.U32(locator) != 1 || Mem.U32(locator + 4) != 0 || Mem.U32(locator + 20) != (uint)(locator - plugin.Start)) continue;
                foreach (ulong before in InPlugin(BitConverter.GetBytes(locator)).Where(at => at % 8 == 0))
                    objects.AddRange(Mem.Find(BitConverter.GetBytes(before + 8), limit: 64).Where(at => at % 8 == 0));
            }
        }
        return objects.Distinct().ToList();
    }
}
