using System.Globalization;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Synthesis;

namespace WingsInTheWildPatcher;

public class Program
{
    private const string SourcePlugin = "Wings in the Wild.esp";
    private const string ScriptName = "critterspawn";

    private static readonly string[] NonWinterSuffixes = { "SPR", "SUM", "AUT" };
    private const string WinterSuffix = "WIN";

    public static async Task<int> Main(string[] args)
    {
        return await SynthesisPipeline.Instance
            .AddPatch<ISkyrimMod, ISkyrimModGetter>(RunPatch)
            .SetTypicalOpen(GameRelease.SkyrimSE, "WingsInTheWild-patcher.esp")
            .Run(args);
    }

    private readonly record struct ScriptInfo(
        IVirtualMachineAdapterGetter Vmad, IScriptEntryGetter Script, string? EditorID);

    public static void RunPatch(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
    {
        var sourceKey = ModKey.FromFileName(SourcePlugin);
        if (state.LoadOrder.TryGetValue(sourceKey)?.Mod is not { } sourceMod)
        {
            throw new Exception(
                $"'{SourcePlugin}' was not found / not enabled in the load order. " +
                "This patcher requires it to be active.");
        }

        var scriptMap = BuildScriptMap(sourceMod);

        int baseCount = ProcessBaseRecords(state, sourceMod, sourceKey);
        var (namingCount, swapCount) = ApplySeasonalVariants(state, scriptMap);

        Console.WriteLine(
            $"[Wings in the Wild] Forwarded '{ScriptName}' onto {baseCount} base record(s), " +
            $"{namingCount} season variant(s), and {swapCount} swap target(s).");
    }

    private static int ProcessBaseRecords(
        IPatcherState<ISkyrimMod, ISkyrimModGetter> state, ISkyrimModGetter sourceMod, ModKey sourceKey)
    {
        int patched = 0;

        foreach (var src in sourceMod.Trees)
        {
            var srcVmad = src.VirtualMachineAdapter;
            var srcScript = FindScript(srcVmad);
            if (srcVmad is null || srcScript is null) continue;
            if (!src.ToLink().TryResolveSimpleContext(state.LinkCache, out var ctx) || ctx is null) continue;

            var vmads = ResolveTreeVmads(state.LinkCache, src.FormKey);
            bool hasOtherScripts = vmads.Any(v => v.Scripts.Any(s => !IsCritterspawn(s.Name)));
            if (ctx.ModKey == sourceKey && !hasOtherScripts) continue;

            var rec = state.PatchMod.Trees.GetOrAddAsOverride(ctx.Record);
            rec.VirtualMachineAdapter = BuildMergedAdapter(vmads, srcVmad, srcScript);
            patched++;
        }

        foreach (var src in sourceMod.Florae)
        {
            var srcVmad = src.VirtualMachineAdapter;
            var srcScript = FindScript(srcVmad);
            if (srcVmad is null || srcScript is null) continue;
            if (!src.ToLink().TryResolveSimpleContext(state.LinkCache, out var ctx) || ctx is null) continue;

            var vmads = ResolveFloraVmads(state.LinkCache, src.FormKey);
            bool hasOtherScripts = vmads.Any(v => v.Scripts.Any(s => !IsCritterspawn(s.Name)));
            if (ctx.ModKey == sourceKey && !hasOtherScripts) continue;

            var rec = state.PatchMod.Florae.GetOrAddAsOverride(ctx.Record);
            rec.VirtualMachineAdapter = BuildMergedAdapter(vmads, srcVmad, srcScript);
            patched++;
        }

        return patched;
    }

    private static Dictionary<FormKey, ScriptInfo> BuildScriptMap(ISkyrimModGetter src)
    {
        var map = new Dictionary<FormKey, ScriptInfo>();
        foreach (var t in src.Trees) TryAddScript(map, t.FormKey, t.EditorID, t.VirtualMachineAdapter);
        foreach (var f in src.Florae) TryAddScript(map, f.FormKey, f.EditorID, f.VirtualMachineAdapter);
        return map;
    }

    private static void TryAddScript(
        Dictionary<FormKey, ScriptInfo> map, FormKey fk, string? editorId, IVirtualMachineAdapterGetter? vmad)
    {
        var script = FindScript(vmad);
        if (vmad is not null && script is not null) map[fk] = new ScriptInfo(vmad, script, editorId);
    }

    private static (int naming, int swap) ApplySeasonalVariants(
        IPatcherState<ISkyrimMod, ISkyrimModGetter> state, Dictionary<FormKey, ScriptInfo> scriptMap)
    {
        if (scriptMap.Count == 0) return (0, 0);

        var byEditorId = new Dictionary<string, FormKey>(StringComparer.OrdinalIgnoreCase);
        foreach (var listing in state.LoadOrder.PriorityOrder)
        {
            if (listing.Mod is not { } mod) continue;
            foreach (var t in mod.Trees)
                if (t.EditorID is { } e) byEditorId.TryAdd(e, t.FormKey);
            foreach (var f in mod.Florae)
                if (f.EditorID is { } e) byEditorId.TryAdd(e, f.FormKey);
        }

        var alreadyPatched = new HashSet<FormKey>();
        int naming = ApplyNamingConvention(state, scriptMap, byEditorId, alreadyPatched);
        int swap = ApplySwapConfigs(state, scriptMap, byEditorId, alreadyPatched);
        return (naming, swap);
    }

    private static int ApplyNamingConvention(
        IPatcherState<ISkyrimMod, ISkyrimModGetter> state,
        Dictionary<FormKey, ScriptInfo> scriptMap,
        Dictionary<string, FormKey> byEditorId,
        HashSet<FormKey> alreadyPatched)
    {
        var bases = scriptMap.Values
            .Where(i => !string.IsNullOrEmpty(i.EditorID))
            .OrderByDescending(i => i.EditorID!.Length)
            .ToList();
        if (bases.Count == 0) return 0;

        int patched = 0;
        foreach (var (editorId, formKey) in byEditorId)
        {
            if (editorId.Length <= 3) continue;
            var suffix = editorId[^3..];
            if (!NonWinterSuffixes.Any(s => s.Equals(suffix, StringComparison.OrdinalIgnoreCase))) continue;

            var stem = editorId[..^3];
            ScriptInfo? match = null;
            foreach (var b in bases)
            {
                if (stem.Contains(b.EditorID!, StringComparison.OrdinalIgnoreCase)) { match = b; break; }
            }
            if (match is null) continue;

            if (!alreadyPatched.Add(formKey)) continue;
            if (ApplyCritterToTarget(state, formKey, match.Value)) patched++;
        }
        return patched;
    }

    private enum Season { NonSeasonal, Spring, Summer, Autumn, Winter }

    private static int ApplySwapConfigs(
        IPatcherState<ISkyrimMod, ISkyrimModGetter> state,
        Dictionary<FormKey, ScriptInfo> scriptMap,
        Dictionary<string, FormKey> byEditorId,
        HashSet<FormKey> alreadyPatched)
    {
        var dataFolder = state.DataFolderPath.Path;
        int patched = 0;
        int filesRead = 0;

        var seasonsDir = Path.Combine(dataFolder, "Seasons");
        if (Directory.Exists(seasonsDir))
        {
            foreach (var file in Directory.EnumerateFiles(seasonsDir, "*.ini"))
            {
                if (SeasonFromFileName(Path.GetFileNameWithoutExtension(file)) == Season.Winter) continue;
                filesRead++;
                patched += ProcessSwapFile(state, scriptMap, byEditorId, file, alreadyPatched);
            }
        }

        if (Directory.Exists(dataFolder))
        {
            foreach (var file in Directory.EnumerateFiles(dataFolder, "*_SWAP.ini"))
            {
                filesRead++;
                patched += ProcessSwapFile(state, scriptMap, byEditorId, file, alreadyPatched);
            }
        }

        if (filesRead > 0)
            Console.WriteLine($"[Wings in the Wild] Read {filesRead} swap config file(s).");
        return patched;
    }

    private static Season SeasonFromFileName(string fileName)
    {
        if (EndsWithToken(fileName, "WIN")) return Season.Winter;
        if (EndsWithToken(fileName, "SPR")) return Season.Spring;
        if (EndsWithToken(fileName, "SUM")) return Season.Summer;
        if (EndsWithToken(fileName, "AUT")) return Season.Autumn;
        return Season.NonSeasonal;

        static bool EndsWithToken(string name, string tok)
            => name.EndsWith("_" + tok, StringComparison.OrdinalIgnoreCase)
               || name.Equals(tok, StringComparison.OrdinalIgnoreCase);
    }

    private static int ProcessSwapFile(
        IPatcherState<ISkyrimMod, ISkyrimModGetter> state,
        Dictionary<FormKey, ScriptInfo> scriptMap,
        Dictionary<string, FormKey> byEditorId,
        string path,
        HashSet<FormKey> alreadyPatched)
    {
        int patched = 0;
        bool inForms = false;

        IEnumerable<string> lines;
        try { lines = File.ReadLines(path); }
        catch { return 0; }

        foreach (var raw in lines)
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith('['))
            {
                inForms = line.Equals("[Forms]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inForms) continue;

            var parts = line.Split('|');
            if (parts.Length < 2) continue;

            if (!TryParseForm(parts[0], state.LinkCache, byEditorId, out var origKey)) continue;
            if (!scriptMap.TryGetValue(origKey, out var info)) continue;

            foreach (var token in parts[1].Split(','))
            {
                if (!TryParseForm(token, state.LinkCache, byEditorId, out var targetKey)) continue;
                if (targetKey == origKey) continue;
                if (!alreadyPatched.Add(targetKey)) continue;
                if (ApplyCritterToTarget(state, targetKey, info)) patched++;
            }
        }

        return patched;
    }

    private static bool ApplyCritterToTarget(
        IPatcherState<ISkyrimMod, ISkyrimModGetter> state, FormKey targetKey, ScriptInfo info)
    {
        var cache = state.LinkCache;

        if (cache.TryResolve<ITreeGetter>(targetKey, out var tree))
        {
            if (IsWinterVariant(tree.EditorID)) return false;
            var vmads = ResolveTreeVmads(cache, targetKey);
            var rec = state.PatchMod.Trees.GetOrAddAsOverride(tree);
            rec.VirtualMachineAdapter = BuildMergedAdapter(vmads, info.Vmad, info.Script);
            return true;
        }
        if (cache.TryResolve<IFloraGetter>(targetKey, out var flora))
        {
            if (IsWinterVariant(flora.EditorID)) return false;
            var vmads = ResolveFloraVmads(cache, targetKey);
            var rec = state.PatchMod.Florae.GetOrAddAsOverride(flora);
            rec.VirtualMachineAdapter = BuildMergedAdapter(vmads, info.Vmad, info.Script);
            return true;
        }

        return false;
    }

    private static bool IsWinterVariant(string? editorId)
        => editorId is not null && editorId.EndsWith(WinterSuffix, StringComparison.OrdinalIgnoreCase);

    private static List<IVirtualMachineAdapterGetter> ResolveTreeVmads(ILinkCache cache, FormKey fk)
    {
        var list = new List<IVirtualMachineAdapterGetter>();
        foreach (var rec in cache.ResolveAll<ITreeGetter>(fk))
            if (rec.VirtualMachineAdapter is { } v) list.Add(v);
        return list;
    }

    private static List<IVirtualMachineAdapterGetter> ResolveFloraVmads(ILinkCache cache, FormKey fk)
    {
        var list = new List<IVirtualMachineAdapterGetter>();
        foreach (var rec in cache.ResolveAll<IFloraGetter>(fk))
            if (rec.VirtualMachineAdapter is { } v) list.Add(v);
        return list;
    }

    private static IScriptEntryGetter? FindScript(IVirtualMachineAdapterGetter? vmad)
        => vmad?.Scripts.FirstOrDefault(s => IsCritterspawn(s.Name));

    private static bool IsCritterspawn(string? name)
        => string.Equals(name, ScriptName, StringComparison.OrdinalIgnoreCase);

    private static string StripComment(string line)
    {
        int idx = line.IndexOf(';');
        return idx >= 0 ? line[..idx] : line;
    }

    private static bool TryParseForm(
        string token, ILinkCache cache, Dictionary<string, FormKey> byEditorId, out FormKey formKey)
    {
        formKey = default;
        token = token.Trim();
        if (token.Length == 0) return false;

        int paren = token.IndexOf('(');
        if (paren >= 0) token = token[..paren].Trim();
        if (token.Length == 0) return false;

        if (token.Contains('~'))
        {
            var seg = token.Split('~');
            if (seg.Length < 2) return false;

            var idPart = seg[0].Trim();
            var plugin = seg[1].Trim();
            if (idPart.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) idPart = idPart[2..];
            if (!uint.TryParse(idPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw))
                return false;
            if (!ModKey.TryFromFileName(plugin, out var mk)) return false;

            var candidate = FormKey.Factory($"{(raw & 0xFFFFFF):X6}:{mk.FileName}");
            if (Resolves(cache, candidate)) { formKey = candidate; return true; }

            var eslCandidate = FormKey.Factory($"{(raw & 0xFFF):X6}:{mk.FileName}");
            if (Resolves(cache, eslCandidate)) { formKey = eslCandidate; return true; }

            formKey = candidate;
            return true;
        }

        if (byEditorId.TryGetValue(token, out formKey)) return true;
        try
        {
            if (cache.TryResolve<ISkyrimMajorRecordGetter>(token, out var rec))
            {
                formKey = rec.FormKey;
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static bool Resolves(ILinkCache cache, FormKey fk)
        => cache.TryResolve<ISkyrimMajorRecordGetter>(fk, out _);

    private static VirtualMachineAdapter BuildMergedAdapter(
        List<IVirtualMachineAdapterGetter> vmadsWinningFirst,
        IVirtualMachineAdapterGetter srcVmad,
        IScriptEntryGetter srcScript)
    {
        VirtualMachineAdapter? result = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var vmad in vmadsWinningFirst)
        {
            if (result is null)
            {
                result = vmad.DeepCopy();
                for (int i = result.Scripts.Count - 1; i >= 0; i--)
                {
                    if (IsCritterspawn(result.Scripts[i].Name))
                        result.Scripts.RemoveAt(i);
                    else
                        seen.Add(result.Scripts[i].Name);
                }
            }
            else
            {
                foreach (var sc in vmad.Scripts)
                {
                    if (IsCritterspawn(sc.Name)) continue;
                    if (seen.Add(sc.Name)) result.Scripts.Add(sc.DeepCopy());
                }
            }
        }

        if (result is null)
        {
            result = srcVmad.DeepCopy();
            for (int i = result.Scripts.Count - 1; i >= 0; i--)
                if (!IsCritterspawn(result.Scripts[i].Name))
                    result.Scripts.RemoveAt(i);
            return result;
        }

        result.Scripts.Add(srcScript.DeepCopy());
        return result;
    }
}
