using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Invoice.Core;

public record RenamePlan(long Id, string Source, string Target, string Hash, string Notice, bool Derived = false, string? Generation = null)
{
    public bool ChangesPath => !StringComparer.OrdinalIgnoreCase.Equals(Source, Target);
}

public record DerivedInvoiceFile(long JobId, long RowId, string SourcePath, string SourceHash, string Identity,
    string Path, string Hash, InvoiceLocation[] Locations, string? Generation = null, bool Retired = false);

public interface IInvoiceSplitter
{
    string Version => "invoice-split-1";
    void Write(byte[] snapshot, bool pdf, bool fullPdfPages, InvoiceLocation[] locations, int? rotation,
        Stream output, CancellationToken token);
}

public sealed class Renaming(Store store, IInvoiceSplitter? splitter = null)
{
    public IReadOnlyList<RenamePlan> Plan(Job job, bool includePreviouslyRenamed = true)
    {
        job = store.GetJob(job.Id);
        if (!job.Finished) return [];
        var rows = store.Rows(job.Id);
        Batch.RequireCurrentOcrRules(rows);
        var result = new List<RenamePlan>();
        var protectedPaths = store.PendingFilePaths();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var occupied = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sources = rows.ToLookup(r => r.SourceId);
        var generated = store.DerivedFiles().ToLookup(f => f.SourceHash, StringComparer.Ordinal);
        foreach (var row in rows.Where(row => row.IsQualified && (includePreviouslyRenamed || !row.IsAtRenamedPath)))
        {
            string source = row.CurrentPath;
            string folder = Path.GetDirectoryName(source)!;
            string extension = Path.GetExtension(source);
            string stem = Normalize.Money(row.Fields.TotalAmount!.Value);
            bool derive = row.SourceInvoiceCount > 1 || row.SourceIncomplete;
            string? generation = null;
            if (derive)
            {
                if (job.Settings.MultiInvoice == MultiInvoiceHandling.ExportOnly) continue;
                if (!CanSplit(row, sources[row.SourceId]))
                {
                    result.Add(new(row.Id, source, source, row.Hash!, "已保留原件，部分页面缺少可用的独立区域。", true));
                    continue;
                }
                extension = FullPdfPages(row, sources[row.SourceId]) ? ".pdf" : row.Locations!.Length > 1 ? ".tiff" : ".png";
                generation = Generation(row, extension);
                var existing = generated[row.Hash!].FirstOrDefault(file => !file.Retired &&
                    Related(file, row) && file.Generation == generation && IsCurrent(file));
                if (existing is not null)
                {
                    result.Add(new(row.Id, existing.Path, existing.Path, row.Hash!, "独立发票已生成", true, generation));
                    continue;
                }
            }
            if (!derive && Normalize.HasAmountName(source, row.Fields.TotalAmount.Value))
            {
                result.Add(new(row.Id, source, source, row.Hash!, "已使用正确名称"));
                continue;
            }
            if (!occupied.TryGetValue(folder, out var names))
            {
                names = Directory.EnumerateFileSystemEntries(folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
                occupied.Add(folder, names);
            }
            string basis = Path.Combine(folder, stem + extension);
            string target = basis;
            int suffix = nextSuffix.GetValueOrDefault(basis, 2);
            for (; names.Contains(target) || reserved.Contains(target) || Store.IsProtectedPath(protectedPaths, target); suffix++)
                target = Path.Combine(folder, $"{stem}_{suffix.ToString(System.Globalization.CultureInfo.InvariantCulture)}{extension}");
            nextSuffix[basis] = suffix;
            reserved.Add(target);
            result.Add(new(row.Id, source, target, row.Hash!, derive ? "生成独立发票，保留原件" : "将重命名", derive, generation));
        }
        return result;
    }

    public void Execute(Job job, IReadOnlyList<RenamePlan> plan, CancellationToken cancellationToken = default,
        bool includePreviouslyRenamed = true)
    {
        if (!store.GetJob(job.Id).Finished) throw new InvalidOperationException("请先处理完任务。");
        var currentPlan = Plan(job, includePreviouslyRenamed).ToDictionary(p => p.Id);
        var protectedPaths = store.PendingFilePaths();
        foreach (var item in plan.Where(p => p.ChangesPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = store.GetRow(item.Id);
            if (row.JobId != job.Id || !row.IsQualified || Store.IsProtectedPath(protectedPaths, row.CurrentPath)) continue;
            if (!currentPlan.TryGetValue(item.Id, out var current) || current != item)
            {
                Failure(row, "文件、业务结果或目标路径已变化，请重新预览计划。");
                continue;
            }
            if (item.Derived) CreateDerived(row, item.Target, item.Generation!, cancellationToken);
            else Apply(row, item.Target, item.Hash, false);
        }
    }

    public void Undo(Job job, long? onlyRow = null)
    {
        foreach (var file in store.DerivedFiles().Where(f => f.JobId == job.Id && (onlyRow is null || f.RowId == onlyRow)))
        {
            var row = store.GetRow(file.RowId);
            try
            {
                DeleteGenerated(file);
                store.Atomic(() =>
                {
                    store.RemoveDerived(file.Path);
                    store.SaveRow(row with { Move = MoveState.Undone, FileMessage = "已撤销生成独立发票。" });
                    store.SaveExport(new(job.Id, file.Path, DateTimeOffset.Now, "撤销生成独立发票", file.SourcePath));
                    store.InvalidateExport(job.Id);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { Failure(row, ex.Message); }
        }
        foreach (var row in store.Rows(job.Id).Where(r => !r.RecoveryProtected && r.Move != MoveState.Pending &&
            (onlyRow is null || r.Id == onlyRow)))
        {
            var history = new Stack<MoveJournal>();
            foreach (var move in store.Moves(row.Id).Reverse())
            {
                if (move.State == MoveState.Renamed) history.Push(move);
                if (move.State == MoveState.Undone) history.TryPop(out _);
            }
            if (history.TryPeek(out var last) && SamePath(last.To, row.CurrentPath))
                Apply(row, last.From, last.Hash, true, last.Identity);
        }
    }

    private static bool FullPdfPages(InvoiceRow row, IEnumerable<InvoiceRow> siblings) =>
        Path.GetExtension(row.CurrentPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase) &&
        row.Locations!.All(location => !SharedPage(row, location.Page, siblings));

    private static bool CanSplit(InvoiceRow row, IEnumerable<InvoiceRow> siblings)
    {
        if (row.Locations is not { Length: > 0 } locations) return false;
        foreach (var location in locations)
        {
            if (!SharedPage(row, location.Page, siblings)) continue;
            if (!location.HasRegion || location.Box!.SequenceEqual(new double[] { 0, 0, 1, 1 })) return false;
            bool sameRegion = siblings.Where(other => other.Id != row.Id).SelectMany(other => other.Locations ?? [])
                .Any(other => other.Page == location.Page && other.HasRegion && location.Box.SequenceEqual(other.Box!));
            if (sameRegion) return false;
        }
        return true;
    }

    private static bool SharedPage(InvoiceRow row, int page, IEnumerable<InvoiceRow> siblings) => siblings.Any(other => other.Id != row.Id &&
        (other.Locations is not { Length: > 0 } || other.Locations.Any(l => l.Page == page)));

    private static bool IsCurrent(DerivedInvoiceFile file)
    {
        try { return Batch.HashFile(file.Path) == file.Hash; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private string Generation(InvoiceRow row, string extension) => InvoiceClassification.Digest(new
    {
        row.Hash, Identity = InvoiceRules.Identity(row.Fields), Name = Normalize.Money(row.Fields.TotalAmount!.Value),
        Extension = extension, Rotation = Rotation(row), Splitter = splitter?.Version ?? "invoice-split-1",
        Locations = row.Locations!.OrderBy(l => l.Page).ThenBy(Store.Pack)
    });

    private static int? Rotation(InvoiceRow row) => row.Automatic?.OcrRotation ?? row.Automatic?.Local?.ContentRotation;

    private static bool Related(DerivedInvoiceFile file, InvoiceRow row) => file.SourceHash == row.Hash &&
        (file.RowId == row.Id || file.Identity == InvoiceRules.Identity(row.Fields) &&
            (SamePath(file.SourcePath, row.CurrentPath) || SamePath(file.SourcePath, row.OriginalPath)));

    private static void DeleteGenerated(DerivedInvoiceFile file)
    {
        try
        {
            using var locked = LockedFile.Open(file.Path, rename: true);
            if (locked.Hash() != file.Hash) throw new IOException("派生发票内容已变化，保留现有文件。");
            locked.Delete();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { }
    }

    private void RetireGenerated(InvoiceRow row, string target)
    {
        var siblings = store.Rows(row.JobId).Where(s => s.SourceId == row.SourceId && s.Id != row.Id).ToArray();
        foreach (var old in store.DerivedFiles().Where(f => !SamePath(f.Path, target) && Related(f, row) &&
            !siblings.Any(s => Related(f, s))))
        {
            try
            {
                DeleteGenerated(old);
                store.RemoveDerived(old.Path);
                store.SaveExport(new(row.JobId, old.Path, DateTimeOffset.Now, "更新独立发票", target));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                store.SaveDerived(old with { Retired = true });
                store.SaveExport(new(row.JobId, old.Path, DateTimeOffset.Now, "保留旧副本", ex.Message));
            }
        }
    }

    private void CreateDerived(InvoiceRow row, string target, string generation, CancellationToken token)
    {
        if (splitter is null) { Failure(row, "当前环境无法生成独立发票。"); return; }
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".invoice-{Guid.NewGuid():N}.tmp");
        try
        {
            var snapshot = Batch.ReadSnapshot(row.CurrentPath, token);
            if (Convert.ToHexString(SHA256.HashData(snapshot)) != row.Hash) throw new IOException("原件内容已变化，请重新读取。");
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                splitter.Write(snapshot, Path.GetExtension(row.CurrentPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase),
                    Path.GetExtension(target).Equals(".pdf", StringComparison.OrdinalIgnoreCase), row.Locations!, Rotation(row), output, token);
                output.Flush(flushToDisk: true);
            }
            string hash = Batch.HashFile(temporary, token);
            if (Batch.HashFile(row.CurrentPath, token) != row.Hash) throw new IOException("原件内容已变化，请重新读取。");
            var file = new DerivedInvoiceFile(row.JobId, row.Id, row.CurrentPath, row.Hash!, InvoiceRules.Identity(row.Fields)!, target, hash, row.Locations!, generation);
            // Persist provenance before publishing so an interrupted run can still exclude its matching output.
            store.SaveDerived(file);
            File.Move(temporary, target, overwrite: false);
            RetireGenerated(row, target);
            store.Atomic(() =>
            {
                store.SaveRow(row with { Move = MoveState.Renamed, FileMessage = $"已生成独立发票：{target}" });
                store.SaveExport(new(row.JobId, target, DateTimeOffset.Now, "生成独立发票", $"{row.Fields.InvoiceNumber} · {row.CurrentPath} · 页/帧 {row.SourcePages}"));
                store.InvalidateExport(row.JobId);
            });
        }
        catch (Exception ex) when (CloudInvoiceRecognition.ImageFailure(ex) || ex is Win32Exception) { Failure(row, ex.Message); }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Recover()
    {
        foreach (var move in store.PendingMoves())
        {
            var row = store.GetRow(move.RowId);
            var from = Probe(move.From, move);
            var to = Probe(move.To, move);
            if (to == Presence.Matches && from is Presence.Missing or Presence.Other)
                Finish(row, move, true, "已恢复并确认文件位于目标路径。", recovered: true);
            else if (from == Presence.Matches && to is Presence.Missing or Presence.Other)
                Finish(row, move, false, "已确认源文件仍在原路径，此次操作未落盘。", recovered: true);
            else
            {
                const string reason = "无法安全确认文件位置，请检查源路径和目标路径，再使用恢复任务重新核对。";
                store.Atomic(() =>
                {
                    store.SaveMove(move with { Message = reason });
                    store.SaveRow(row with { FileMessage = $"{reason} {move.From} → {move.To}" });
                });
            }
        }
    }

    private void Apply(InvoiceRow row, string target, string expectedHash, bool undo, string? expectedIdentity = null)
    {
        try
        {
            using var file = LockedFile.Open(row.CurrentPath, rename: true);
            var actualHash = file.Hash();
            if (row.Hash != actualHash)
                InvalidateSnapshot(row, "文件内容已变化，请恢复任务。");
            if (actualHash != expectedHash || expectedIdentity is not null && expectedIdentity != file.Identity)
            {
                Failure(store.GetRow(row.Id), "文件内容或文件标识已变化，取消文件操作。");
                return;
            }
            var move = store.PrepareMove(row, target, file.Identity, undo, expectedHash);
            try { file.MoveTo(target); }
            catch (Win32Exception ex)
            {
                Finish(row, move, false, ex.Message);
                return;
            }
            Finish(row, move, true, undo ? "已恢复先前文件名。" : "重命名完成。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            if (store.GetRow(row.Id).Move != MoveState.Pending)
            {
                if (ex is Win32Exception { NativeErrorCode: 2 or 3 })
                    InvalidateSnapshot(row, "找不到当前文件，请恢复任务。");
                Failure(store.GetRow(row.Id), ex.Message);
            }
        }
    }

    private void InvalidateSnapshot(InvoiceRow row, string reason) => store.Atomic(() =>
    {
        var job = store.GetJob(row.JobId);
        store.SaveJob(job with { Finished = false });
        store.InvalidateExport(row.JobId);
        store.SaveRow(store.GetRow(row.Id) with { Validation = ValidationState.Stale, Message = reason });
    });

    private void Finish(InvoiceRow row, MoveJournal move, bool success, string note, bool recovered = false)
    {
        var state = success ? move.Undo ? MoveState.Undone : MoveState.Renamed : MoveState.Failed;
        store.Atomic(() =>
        {
            store.SaveMove(move with { State = state, Message = note });
            if (success) store.InvalidateExport(row.JobId);
            var current = store.GetRow(row.Id);
            store.SaveRow(current with { Move = state, FileMessage = note,
                CurrentPath = success ? move.To : move.From });
            store.RequireRescanAfterMove(move, recovered);
        });
    }

    private void Failure(InvoiceRow row, string note) => store.Atomic(() =>
    {
        store.InvalidateExport(row.JobId);
        store.SaveRow(store.GetRow(row.Id) with { Move = MoveState.Failed, FileMessage = note });
    });

    private static bool SamePath(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);
    private enum Presence { Missing, Matches, Other, Inaccessible }
    private static Presence Probe(string path, MoveJournal move)
    {
        try
        {
            using var file = LockedFile.Open(path, rename: false);
            return file.Identity == move.Identity && file.Hash() == move.Hash ? Presence.Matches : Presence.Other;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { return Presence.Missing; }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException) { return Presence.Inaccessible; }
    }
}

internal sealed class LockedFile : IDisposable
{
    private readonly FileStream stream;
    public string Identity { get; }

    private LockedFile(SafeFileHandle handle, string identity)
    {
        stream = new FileStream(handle, FileAccess.Read);
        Identity = identity;
    }

    public static LockedFile Open(string path, bool rename)
    {
        var handle = CreateFileW(Extended(path), 0x80000000 | (rename ? 0x10000u : 0u), 1, 0, 3, 0x00200000, 0);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || info.IndexHigh == 0 && info.IndexLow == 0)
                throw new IOException("文件系统无法提供安全移动所需的文件标识，或源文件是重解析点。");
            return new LockedFile(handle, $"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}");
        }
        catch { handle.Dispose(); throw; }
    }

    // Resolve aliases of an existing endpoint, or resolve its parent when the reserved name is vacant.
    internal static string? ResolvePath(string path)
    {
        if (FinalName(path) is { } existing) return existing;
        string? parent = Path.GetDirectoryName(path);
        return parent is not null && FinalName(parent) is { } resolved
            ? Path.Combine(resolved, Path.GetFileName(path)) : null;

        static string? FinalName(string path)
        {
            using var handle = CreateFileW(Extended(path), 0, 7, 0, 3, 0x02000000, 0);
            if (handle.IsInvalid) return null;
            var buffer = new StringBuilder(512);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length >= buffer.Capacity && length < 32768)
            {
                buffer.EnsureCapacity((int)length + 1);
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            }
            return length > 0 && length < buffer.Capacity ? buffer.ToString() : null;
        }
    }

    public string Hash()
    {
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public void MoveTo(string path)
    {
        // FILE_RENAME_INFO on x64. A zero ReplaceIfExists makes this an atomic no-replace rename.
        byte[] target = Encoding.Unicode.GetBytes(Extended(path));
        byte[] info = new byte[Math.Max(24, 20 + target.Length + 2)];
        BitConverter.GetBytes(target.Length).CopyTo(info, 16);
        target.CopyTo(info, 20);
        if (!SetFileInformationByHandle(stream.SafeFileHandle, 3, info, (uint)info.Length))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Delete()
    {
        // FILE_DISPOSITION_INFO marks this verified handle for deletion on close.
        if (!SetFileInformationByHandle(stream.SafeFileHandle, 4, [1], 1))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static string Extended(string path)
    {
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\?\")) return path;
        return path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    public void Dispose() => stream.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] info, uint length);
}
