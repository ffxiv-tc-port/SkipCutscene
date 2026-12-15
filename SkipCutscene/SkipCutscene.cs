using System;
using System.Linq;
using Dalamud;
using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace SkipCutscene;

// 本檔假設與契約:建構子跑在背景執行緒（manifest 沒開 LoadSync）,只解析與讀回;載入時套用排到框架執行緒,
//   回呼在 _sync 鎖內自判已卸載與設定。前提:三個 IsPlayCutscene 只在主執行緒被呼叫（寫入因而不撞執行中的指令）。
//   8 道閘門都不跨 64 位元組快取行;改版換位址或偏移要重算。
// 還原（Dispose）由 Dalamud 排到框架執行緒（CanUnloadAsync=false）;Dalamud 關閉時例外、可能就地執行（_sync 排除重疊）。
//   不可開 CanUnloadAsync、不可把套用或還原方向的寫入搬到背景執行緒。

public class SkipCutscene : IDalamudPlugin
{
    // ── 為什麼是「三個函式 × 每函式多道閘門」 ──────────────────────────────
    // 遊戲有三個都叫 "IsPlayCutscene" 的取值器,不同導演型別的過場分派到不同實作,只 patch 一個會漏掉另外兩個。
    // 三者前導不同(A、B 的 G1 前導不同,C 沒有 G1);回傳的 bl 預設 1(播放),閘門一成立就短路到結尾、照播。
    // 閘門 NOP 掉後流程一律走到 IsCutsceneSeen:看過就不播、沒看過照播。G2／G3 讀的是遊戲設定
    // CutsceneSkipIsContents(「自動跳過已經看過一次的任務內過場動畫」)⇒ 套用後該設定不論開關都不再影響。

    // 🔴 為什麼用「函式錨 + 固定偏移」而不是「每道閘門一條特徵碼」:三個函式的閘門群位元組完全相同,
    //   唯一能區分的是各函式專屬的前導碼。所以每個函式用一條落在專屬前導碼的錨特徵碼
    //   (不含任何 rip 相對位移位元組 ⇒ 改版不會因為位址挪動而把錨指到別處),閘門位址 = 錨 + 固定偏移,
    //   每道閘門在寫入前仍逐字讀回比對(見 TryReadSite)。

    // 🔴 錨都落在「不會被本外掛改寫」的位元組上(我們只改 je/jne 那兩個 byte),
    //   所以即使上一次載入沒還原乾淨(閘門停在 90 90),重載時錨照樣命中,
    //   讀回比對再把 90 90 認成「已 patch」而不誤報。

    // 一道閘門 = 一個 2-byte 條件跳躍,NOP 後等長(90 90)。不讀新的記憶體位置:
    // G3 拿掉後 G2 讀的 +0x20 與原碼已讀的 +0x18 在同一格設定項裡。
    private sealed class Gate(string label, int offset, byte[] original)
    {
        public string Label { get; } = label;

        /// <summary>相對於函式錨的偏移(離線驗證)。</summary>
        public int Offset { get; } = offset;

        /// <summary>這個位置的原始跳躍位元組(逐字)。</summary>
        public byte[] Original { get; } = original;

        /// <summary>解析後的絕對位址 = 錨 + Offset。</summary>
        public nint Address { get; set; }
    }

    /// <summary>函式不在作用中的原因;只用來回報,不影響寫入判斷。</summary>
    private enum FunctionFault
    {
        None,
        AnchorNotFound,
        SiteMismatch,
        WriteFailed,
    }

    private enum WriteResult
    {
        AlreadyTarget,
        Written,
        Failed,
    }

    /// <summary>一次套用／還原的逐道閘門計數,只寫進 log。</summary>
    private sealed class PatchCounts
    {
        public int Written;
        public int AlreadyTarget;
        public int Failed;
        public int SkippedFunctions;
    }

    // 一個函式 = 一個 IsPlayCutscene 取值器;錨特徵碼 + 它底下的所有閘門。
    private sealed class FunctionPatch(string name, string anchorSig, Gate[] gates)
    {
        public string Name { get; } = name;

        public string AnchorSig { get; } = anchorSig;

        public Gate[] Gates { get; } = gates;

        /// <summary>錨找到 ＋ 所有閘門都通過位元組驗證。false ＝ 這個函式一個 byte 都不會寫。</summary>
        public bool Armed { get; set; }

        /// <summary>我們相信這個函式的 patch 目前套用中(只用來誠實回報殘留狀態)。</summary>
        public bool Applied { get; set; }

        public FunctionFault Fault { get; set; }
    }

    // patch 內容:把 2-byte 條件跳躍換成兩個 nop。所有閘門共用。
    private static readonly byte[] Nop2 = [0x90, 0x90];

    // ── 三個 IsPlayCutscene 的錨與閘門 ──────
    //   錨特徵碼必須在 .text 唯一命中(TryScanText 只取第一個);各閘門相對於錨的偏移與原始位元組寫在下面的表裡。
    //   G1 = jne(虛擬呼叫結果閘門,C 沒有這一道) / G3 = je(cmp [rax+0x18],0) / G2 = je(cmp [rax+0x20],0)。
    //   錨:A = mov rcx,[rax]; test [rcx+0x344],bl / B = mov rdx,[rcx]; mov r8,[rdx+0xad8] / C = mov edx,0xde; add rcx,0x10; mov rdi,rax
    private readonly FunctionPatch[] _functions =
    [
        new FunctionPatch("IsPlayCutscene(A)", "48 8B 08 84 99 44 03 00 00",
        [
            new Gate("A-G1", 0x1C, [0x75, 0x39]),
            new Gate("A-G3", 0x37, [0x74, 0x1E]),
            new Gate("A-G2", 0x3D, [0x74, 0x18]),
        ]),
        new FunctionPatch("IsPlayCutscene(B)", "48 8B 11 4C 8B 82 D8 0A 00 00",
        [
            new Gate("B-G1", 0x11, [0x75, 0x39]),
            new Gate("B-G3", 0x2C, [0x74, 0x1E]),
            new Gate("B-G2", 0x32, [0x74, 0x18]),
        ]),
        new FunctionPatch("IsPlayCutscene(C)", "BA DE 00 00 00 48 83 C1 10 48 8B F8",
        [
            new Gate("C-G3", 0x15, [0x74, 0x1E]),
            new Gate("C-G2", 0x1B, [0x74, 0x18]),
        ]),
    ];

    private readonly Config _config;
    private readonly IPluginLog _log;

    // 所有記憶體寫入與 _disposed 都在這把鎖內;平常只有框架執行緒會拿,只為 Dalamud 關閉時就地 Dispose 的例外。
    private readonly object _sync = new();
    private bool _disposed;

    private bool _commandRegistered;

    public SkipCutscene(IPluginLog pluginLog)
    {
        _log = pluginLog;

        if (Interface.GetPluginConfig() is not Config configuration || configuration.Version == 0)
            configuration = new Config { IsEnabled = true, Version = 1 };

        _config = configuration;

        Localization.Init(Interface.AssemblyLocation.DirectoryName);

        var moduleBase = SigScanner.Module.BaseAddress.ToInt64();
        foreach (var fn in _functions)
            ResolveFunction(fn, moduleBase);

        if (_functions.All(f => !f.Armed))
        {
            _log.Information(
                "[SkipCutscene] 找不到任何 IsPlayCutscene 的特徵碼,已停用以保護遊戲——可能是遊戲改版。");
            if (_config.IsEnabled)
                NotifyLoadDegraded(CountEffective(true));
            RegisterCommand();
            return;
        }

        _log.Information(
            "[SkipCutscene] 就緒:{0}/{1} 個 IsPlayCutscene 取值器通過位元組驗證。",
            _functions.Count(f => f.Armed),
            _functions.Length);

        if (_config.IsEnabled)
            _ = Framework.RunOnFrameworkThread(ApplyOnLoad);

        RegisterCommand();
    }

    /// <summary>載入時套用;只在框架執行緒跑。卸載後或 /sc 已先停用就不寫。</summary>
    private void ApplyOnLoad()
    {
        try
        {
            int active;
            lock (_sync)
            {
                if (_disposed || !_config.IsEnabled)
                    return;

                var counts = SetEnabled(true);
                active = CountEffective(true);
                LogCounts("載入時套用", counts, active);
            }

            NotifyLoadDegraded(active);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[SkipCutscene] 載入時套用失敗。");
        }
    }

    public void Dispose()
    {
        if (_commandRegistered)
        {
            CommandManager.RemoveHandler("/sc");
            _commandRegistered = false;
        }

        // 還原路徑同樣要驗:SetEnabled(false) 內部先確認每道閘門現場是「原始」或
        // 「我們寫進去的 90 90」兩者之一,不符就整個函式放棄 —— 絕不盲寫回去。
        PatchCounts counts;
        lock (_sync)
        {
            _disposed = true;
            counts = SetEnabled(false);
        }

        LogCounts("卸載還原", counts, CountEffective(false));

        if (_functions.Any(f => f.Applied))
        {
            _log.Information(
                "[SkipCutscene] 部分還原被拒絕(現場與預期不符),patch 可能仍留在遊戲記憶體中;" +
                "重新啟動遊戲即可完全復原。");
        }

        GC.SuppressFinalize(this);
    }

    public string Name => "SkipCutscene";

    [PluginService] public IDalamudPluginInterface Interface { get; private set; }

    [PluginService] public ISigScanner SigScanner { get; private set; }

    [PluginService] public ICommandManager CommandManager { get; private set; }

    [PluginService] public IChatGui ChatGui { get; private set; }

    [PluginService] public IFramework Framework { get; private set; }

    /// <summary>設定為啟用時,載入當下生效數不足就在聊天欄提示一次;只讀狀態、不寫記憶體。</summary>
    private void NotifyLoadDegraded(int active)
    {
        // 登入前印的訊息使用者不一定看得到,所以以 /sc 回應為主、這裡只補一次。
        if (active >= _functions.Length)
            return;

        if (active > 0)
        {
            ChatGui.PrintError(string.Format(
                "Skip Cutscene: only {0}/{1} cutscene checks are active; some cutscenes will still play (game update? see the log for details)."
                    .Loc(),
                active,
                _functions.Length));
            return;
        }

        ChatGui.PrintError(
            "Skip Cutscene: none of the three cutscene checks are active (game update?); previously viewed cutscenes will play as usual."
                .Loc());
        PrintInactiveReasons(true);
    }

    /// <summary>逐一印出不在 <paramref name="isEnable" /> 狀態的函式與原因。</summary>
    private void PrintInactiveReasons(bool isEnable)
    {
        foreach (var fn in _functions)
        {
            if (IsEffective(fn, isEnable))
                continue;

            var template = isEnable
                ? "Skip Cutscene: {0} is not active ({1}); cutscenes it decides will still play."
                : "Skip Cutscene: {0} could not be restored ({1}); restart the game to fully revert.";
            ChatGui.PrintError(string.Format(template.Loc(), fn.Name, FaultText(fn.Fault)));
        }
    }

    /// <summary>對每個已武裝的函式套用 / 還原 patch,回傳逐道閘門的計數。</summary>
    private PatchCounts SetEnabled(bool isEnable)
    {
        var counts = new PatchCounts();
        foreach (var fn in _functions)
            SetFunctionEnabled(fn, isEnable, counts);
        return counts;
    }

    /// <summary>
    ///     套用方向:已武裝且確認已套用的函式數。還原方向:我們不認為還有 patch 殘留的函式數
    ///     (從未武裝的函式本來就沒寫過,算已還原)。
    /// </summary>
    private int CountEffective(bool isEnable) =>
        isEnable ? _functions.Count(f => f.Armed && f.Applied) : _functions.Count(f => !f.Applied);

    private bool IsEffective(FunctionPatch fn, bool isEnable) => isEnable ? fn.Armed && fn.Applied : !fn.Applied;

    private void LogCounts(string action, PatchCounts counts, int effective)
    {
        _log.Information(
            "[SkipCutscene] {0}:寫入 {1}、已是目標 {2}、失敗 {3} 道閘門,略過 {4} 個函式;生效 {5}/{6}。",
            action,
            counts.Written,
            counts.AlreadyTarget,
            counts.Failed,
            counts.SkippedFunctions,
            effective,
            _functions.Length);
    }

    private void ResolveFunction(FunctionPatch fn, long moduleBase)
    {
        // ScanText 找不到時擲 KeyNotFoundException,不是回 IntPtr.Zero;用 TryScanText
        // 才能把「特徵碼斷了」變成一行看得到的 Information 而不是建構子直接爆掉。
        if (!SigScanner.TryScanText(fn.AnchorSig, out var anchor))
        {
            fn.Fault = FunctionFault.AnchorNotFound;
            _log.Information("[SkipCutscene] {0} 錨特徵碼找不到,略過此函式(可能是遊戲改版)。", fn.Name);
            return;
        }

        _log.Information(
            "[SkipCutscene] {0} 錨 [\"ffxiv_dx11.exe\"+{1}]",
            fn.Name,
            (anchor.ToInt64() - moduleBase).ToString("X"));

        // fail-closed:寫任何一個 byte 之前,先確認這個函式的每一道閘門現場都是
        // 我們認得的東西。任何一道對不上 → 整個函式不武裝(絕不半套 patch)。
        var allAlreadyPatched = true;
        foreach (var gate in fn.Gates)
        {
            gate.Address = anchor + gate.Offset;
            if (!TryReadSite(fn.Name, gate, out var current))
            {
                fn.Fault = FunctionFault.SiteMismatch;
                return;
            }

            if (!BytesEqual(current, Nop2))
                allAlreadyPatched = false;
        }

        fn.Armed = true;

        // 全部已經是 90 90 = 上一次載入沒還原乾淨(或別的外掛也 patch 了)。
        // 不是錯誤,只是「已生效」,不要重複寫也不要誤報。
        fn.Applied = allAlreadyPatched;

        _log.Information("[SkipCutscene] {0} 全部 {1} 道閘門與預期相符,可用。", fn.Name, fn.Gates.Length);
    }

    private void SetFunctionEnabled(FunctionPatch fn, bool isEnable, PatchCounts counts)
    {
        if (!fn.Armed)
        {
            counts.SkippedFunctions++;
            return;
        }

        // 第一階段:這個函式的每一道閘門全部驗過才動手。半套 patch(一道改了一道
        // 沒改)會留下我們自己也還原不回去的狀態,所以只要有一道對不上,一個 byte
        // 都不寫,並解除這個函式的武裝。
        var currents = new byte[fn.Gates.Length][];
        for (var i = 0; i < fn.Gates.Length; i++)
        {
            if (TryReadSite(fn.Name, fn.Gates[i], out currents[i]))
                continue;

            fn.Armed = false;
            fn.Fault = FunctionFault.SiteMismatch;
            counts.SkippedFunctions++;
            _log.Information(
                "[SkipCutscene] {0} 目標指令與預期不符,已停用此函式以保護遊戲——可能是遊戲改版。",
                fn.Name);
            return;
        }

        // 第二階段:只寫真的需要改的位元組。
        var allWritten = true;
        for (var i = 0; i < fn.Gates.Length; i++)
        {
            var desired = isEnable ? Nop2 : fn.Gates[i].Original;
            switch (WriteSite(fn.Name, fn.Gates[i], currents[i], desired))
            {
                case WriteResult.AlreadyTarget:
                    counts.AlreadyTarget++;
                    break;
                case WriteResult.Written:
                    counts.Written++;
                    break;
                default:
                    counts.Failed++;
                    allWritten = false;
                    break;
            }
        }

        if (allWritten)
        {
            fn.Applied = isEnable;
            fn.Fault = FunctionFault.None;
        }
        else
        {
            fn.Fault = FunctionFault.WriteFailed;
        }
    }

    private void RegisterCommand()
    {
        _commandRegistered = CommandManager.AddHandler("/sc", new CommandInfo(OnCommand)
        {
            HelpMessage = "/sc: skip cutscene enable/disable.".Loc(),
        });
    }

    /// <summary>
    ///     讀回目標位址現在的位元組,並與「原始」「已 patch」兩組期望值逐字比對。
    ///     兩者皆不符 ＝ 不認得的現場,回 false(呼叫端一律停用該函式的寫入能力)。
    /// </summary>
    private bool TryReadSite(string fnName, Gate gate, out byte[] current)
    {
        current = [];

        if (gate.Address == nint.Zero)
        {
            _log.Information("[SkipCutscene] {0}/{1} 位址是 0,已停用以保護遊戲。", fnName, gate.Label);
            return false;
        }

        // ReadProcessMemory 由核心驗證可讀性,位址壞掉是回 false 而不是 AccessViolation。
        if (!SafeMemory.ReadBytes(gate.Address, gate.Original.Length, out var buffer) ||
            buffer.Length != gate.Original.Length)
        {
            _log.Information(
                "[SkipCutscene] {0}/{1} 讀取失敗(位址 {2}),已停用以保護遊戲。",
                fnName,
                gate.Label,
                gate.Address.ToInt64().ToString("X"));
            return false;
        }

        current = buffer;

        if (BytesEqual(buffer, gate.Original) || BytesEqual(buffer, Nop2))
            return true;

        _log.Information(
            "[SkipCutscene] {0}/{1} 目標指令與預期不符:位址 {2} 現在是 [{3}],預期原始 [{4}] 或已 patch [{5}]。",
            fnName,
            gate.Label,
            gate.Address.ToInt64().ToString("X"),
            Hex(buffer),
            Hex(gate.Original),
            Hex(Nop2));
        return false;
    }

    /// <summary>
    ///     把 <paramref name="desired" /> 寫進去。現場已經是目標值就不重複寫。
    ///     Failed 以外的結果都表示「現場現在確實等於 desired」。
    /// </summary>
    private WriteResult WriteSite(string fnName, Gate gate, byte[] current, byte[] desired)
    {
        if (BytesEqual(current, desired))
            return WriteResult.AlreadyTarget;

        if (SafeMemory.WriteBytes(gate.Address, desired))
            return WriteResult.Written;

        _log.Information(
            "[SkipCutscene] {0}/{1} 寫入失敗(位址 {2},WriteProcessMemory 回 false)。",
            fnName,
            gate.Label,
            gate.Address.ToInt64().ToString("X"));
        return WriteResult.Failed;
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }

        return true;
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

    private static string FaultText(FunctionFault fault) => fault switch
    {
        FunctionFault.AnchorNotFound => "signature not found".Loc(),
        FunctionFault.WriteFailed => "memory write failed".Loc(),
        _ => "target instructions do not match".Loc(),
    };

    private void OnCommand(string command, string arguments)
    {
        if (!string.Equals(command, "/sc", StringComparison.OrdinalIgnoreCase)) return;

        if (_functions.All(f => !f.Armed))
        {
            ChatGui.PrintError(
                "Skip Cutscene: disabled to protect the game - the target instructions do not match what this plugin expects (game update?)."
                    .Loc());
            return;
        }

        var desired = !_config.IsEnabled;
        PatchCounts counts;
        int effective;
        lock (_sync)
        {
            if (_disposed)
                return;

            counts = SetEnabled(desired);
            effective = CountEffective(desired);
        }

        LogCounts(desired ? "/sc 套用" : "/sc 還原", counts, effective);

        // SetEnabled 可能在這一刻才發現現場對不上而解除所有函式的武裝 —— 那就不要謊報成功。
        if (_functions.All(f => !f.Armed))
        {
            ChatGui.PrintError(
                "Skip Cutscene: disabled to protect the game - the target instructions do not match what this plugin expects (game update?)."
                    .Loc());
            return;
        }

        _config.IsEnabled = desired;
        Interface.SavePluginConfig(_config);

        ChatGui.Print(string.Format(
            desired
                ? "Skip Cutscene: Enabled ({0}/{1} cutscene checks active)".Loc()
                : "Skip Cutscene: Disabled ({0}/{1} cutscene checks restored)".Loc(),
            effective,
            _functions.Length));

        PrintInactiveReasons(desired);
    }
}
