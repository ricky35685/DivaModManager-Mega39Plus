using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager
{
    internal enum QuickSongJumpStatus
    {
        Success,
        InvalidSongId,
        GameNotRunning,
        MultipleGameProcesses,
        CannotOpenProcess,
        UnsupportedBuild,
        MemoryReadFailed,
        MemoryWriteFailed,
        Cancelled
    }

    internal sealed class QuickSongJumpResult
    {
        private QuickSongJumpResult(QuickSongJumpStatus status, string message, int? processId = null)
        {
            Status = status;
            Message = message;
            ProcessId = processId;
        }

        internal QuickSongJumpStatus Status { get; }
        internal string Message { get; }
        internal int? ProcessId { get; }
        internal bool Success => Status == QuickSongJumpStatus.Success;

        public override string ToString() => Message;

        internal static QuickSongJumpResult Ok(int processId) =>
            new QuickSongJumpResult(QuickSongJumpStatus.Success, "已跳转到游戏选歌界面。", processId);

        internal static QuickSongJumpResult Fail(QuickSongJumpStatus status, string message, int? processId = null) =>
            new QuickSongJumpResult(status, message, processId);
    }

    internal readonly struct QuickSongJumpWrite
    {
        internal QuickSongJumpWrite(IntPtr address, int value, string label)
        {
            Address = address;
            Value = value;
            Label = label;
        }

        internal IntPtr Address { get; }
        internal int Value { get; }
        internal string Label { get; }
    }

    // The offsets are the ones used by the supplied quick-song-jump toy and
    // DIVA-live v0.2.0 for the current MEGA39+ Windows build.
    internal readonly struct QuickSongJumpLayout
    {
        internal const long LastSelectedPvIdOffset = 0x12B6350;
        internal const long LastSelectedSortOffset = 0x12B6354;
        internal const long LastSelectedDifficultyOffset = 0x12B635C;
        internal const long EdenPointerOffset = 0x105F460;
        internal const long ChangeSongSelectOffset = 0xCC61098;
        internal const long StartChangeOffset = 0xCC610A0;

        internal QuickSongJumpLayout(IntPtr moduleBase, bool edenLayout)
        {
            var adjustment = edenLayout ? EdenPointerOffset : 0;
            LastSelectedPvId = Add(moduleBase, LastSelectedPvIdOffset + adjustment);
            LastSelectedSort = Add(moduleBase, LastSelectedSortOffset + adjustment);
            LastSelectedDifficulty = Add(moduleBase, LastSelectedDifficultyOffset + adjustment);
            ChangeSongSelect = Add(moduleBase, ChangeSongSelectOffset);
            StartChange = Add(moduleBase, StartChangeOffset);
            EdenLayout = edenLayout;
        }

        internal bool EdenLayout { get; }
        internal IntPtr LastSelectedPvId { get; }
        internal IntPtr LastSelectedSort { get; }
        internal IntPtr LastSelectedDifficulty { get; }
        internal IntPtr ChangeSongSelect { get; }
        internal IntPtr StartChange { get; }

        internal IReadOnlyList<QuickSongJumpWrite> BuildWrites(int pvId)
        {
            return new[]
            {
                new QuickSongJumpWrite(ChangeSongSelect, 6, "选歌准备"),
                new QuickSongJumpWrite(StartChange, 2, "开始切歌"),
                new QuickSongJumpWrite(LastSelectedPvId, pvId, "PV 编号"),
                new QuickSongJumpWrite(LastSelectedSort, 1, "排序"),
                new QuickSongJumpWrite(LastSelectedDifficulty, 19, "难度"),
                new QuickSongJumpWrite(ChangeSongSelect, 5, "提交选歌"),
                new QuickSongJumpWrite(StartChange, 2, "刷新歌曲")
            };
        }

        private static IntPtr Add(IntPtr value, long offset)
        {
            unchecked
            {
                return new IntPtr(value.ToInt64() + offset);
            }
        }
    }

    internal sealed class GameQuickSongJumpService
    {
        private const string GameProcessName = "DivaMegaMix";
        private const int MaximumSupportedPvId = 99999;
        private const int ProcessVmOperation = 0x0008;
        private const int ProcessVmRead = 0x0010;
        private const int ProcessVmWrite = 0x0020;
        private const int ProcessQueryInformation = 0x0400;
        private const int EdenProbeValue = 0;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

        internal async Task<QuickSongJumpResult> JumpAsync(int pvId, CancellationToken token = default)
        {
            if (pvId <= 0 || pvId > MaximumSupportedPvId)
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.InvalidSongId, "歌曲没有有效的 PV 编号。" );

            var acquired = false;
            try
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                return await Task.Run(() => Jump(pvId, token), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.Cancelled, "已取消歌曲跳转。" );
            }
            finally
            {
                if (acquired)
                    gate.Release();
            }
        }

        private static QuickSongJumpResult Jump(int pvId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(GameProcessName);
            }
            catch (Exception exception)
            {
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.GameNotRunning,
                    "无法读取游戏进程。" + UserErrorMessage.From(exception));
            }

            using var process = SelectProcess(processes, out var selectionStatus, out var selectionMessage);
            foreach (var item in processes.Where(item => item != process))
                item.Dispose();
            if (process == null)
                return QuickSongJumpResult.Fail(selectionStatus, selectionMessage);

            int processId;
            IntPtr moduleBase;
            try
            {
                processId = process.Id;
                moduleBase = process.MainModule?.BaseAddress ?? IntPtr.Zero;
            }
            catch (Exception exception)
            {
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.CannotOpenProcess,
                    "无法取得游戏模块基地址。" + UserErrorMessage.From(exception));
            }
            if (moduleBase == IntPtr.Zero)
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.UnsupportedBuild,
                    "无法取得游戏模块基地址，当前游戏版本可能不受支持。", processId);

            var handle = OpenProcess(
                ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessQueryInformation,
                false,
                processId);
            if (handle == IntPtr.Zero)
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.CannotOpenProcess,
                    "无法打开游戏进程。请确认管理器和游戏使用相同的权限运行。", processId);

            try
            {
                var direct = new QuickSongJumpLayout(moduleBase, edenLayout: false);
                if (!TryReadInt(handle, direct.LastSelectedPvId, out var selectedPvId))
                    return QuickSongJumpResult.Fail(QuickSongJumpStatus.MemoryReadFailed,
                        "无法读取游戏选歌状态，当前游戏版本可能不受支持。", processId);

                var layout = direct;
                if (selectedPvId == EdenProbeValue)
                {
                    layout = new QuickSongJumpLayout(moduleBase, edenLayout: true);
                    if (!TryReadInt(handle, layout.LastSelectedPvId, out selectedPvId))
                        return QuickSongJumpResult.Fail(QuickSongJumpStatus.MemoryReadFailed,
                            "无法读取游戏选歌状态，当前游戏版本可能不受支持。", processId);
                }

                if (selectedPvId < 0 || selectedPvId > MaximumSupportedPvId)
                    return QuickSongJumpResult.Fail(QuickSongJumpStatus.UnsupportedBuild,
                        "游戏选歌状态与当前版本不匹配，已停止写入。", processId);

                foreach (var write in layout.BuildWrites(pvId))
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryWriteInt(handle, write.Address, write.Value))
                        return QuickSongJumpResult.Fail(QuickSongJumpStatus.MemoryWriteFailed,
                            "写入游戏选歌状态失败（" + write.Label + "）。", processId);
                    if (write.Label == "开始切歌")
                        Thread.Sleep(30);
                }
                return QuickSongJumpResult.Ok(processId);
            }
            catch (OperationCanceledException)
            {
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.Cancelled, "已取消歌曲跳转。", processId);
            }
            catch (Exception exception)
            {
                return QuickSongJumpResult.Fail(QuickSongJumpStatus.MemoryWriteFailed,
                    "操作游戏内存失败。" + UserErrorMessage.From(exception), processId);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private static Process SelectProcess(Process[] processes, out QuickSongJumpStatus status, out string message)
        {
            if (processes == null || processes.Length == 0)
            {
                status = QuickSongJumpStatus.GameNotRunning;
                message = "没有检测到 MEGA39+ 游戏进程。请先启动游戏并进入选歌界面。";
                return null;
            }
            if (processes.Length > 1)
            {
                status = QuickSongJumpStatus.MultipleGameProcesses;
                message = "检测到多个 MEGA39+ 游戏进程。请关闭多余的游戏进程后再跳转。";
                return null;
            }
            status = QuickSongJumpStatus.Success;
            message = String.Empty;
            return processes[0];
        }

        private static bool TryReadInt(IntPtr handle, IntPtr address, out int value)
        {
            var buffer = new byte[sizeof(int)];
            if (!ReadProcessMemory(handle, address, buffer, (UIntPtr)buffer.Length, out var read) ||
                read.ToUInt64() != (ulong)buffer.Length)
            {
                value = 0;
                return false;
            }
            value = BitConverter.ToInt32(buffer, 0);
            return true;
        }

        private static bool TryWriteInt(IntPtr handle, IntPtr address, int value)
        {
            var buffer = BitConverter.GetBytes(value);
            return WriteProcessMemory(handle, address, buffer, (UIntPtr)buffer.Length, out var written) &&
                written.ToUInt64() == (ulong)buffer.Length;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(
            IntPtr process,
            IntPtr address,
            [Out] byte[] buffer,
            UIntPtr size,
            out UIntPtr bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(
            IntPtr process,
            IntPtr address,
            [In] byte[] buffer,
            UIntPtr size,
            out UIntPtr bytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
