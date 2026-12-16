using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace DiskLoom.Core.Services;

public enum RecycleFailureAction
{
    Skip,
    SkipAll,
    Retry,
    Cancel
}

public enum RecycleFailureKind
{
    InUse,
    AccessDenied,
    RecycleBinUnavailable,
    TooLargeForRecycleBin,
    PathTooLong,
    Other
}

public sealed record RecycleFailureInfo(
    string Path,
    RecycleFailureKind Kind,
    int HResult,
    string Message,
    IReadOnlyList<string> LockingProcesses,
    bool CanRetry = true);

public sealed record RecycleBatchResult(
    IReadOnlyList<string> RecycledTopLevelPaths,
    IReadOnlyList<RecycleFailureInfo> FailedItems,
    bool Canceled);

internal static class ShellRecycleService
{
    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofAllowUndo = 0x0040;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint RecycleFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi | FofxRecycleOnDelete;

    private const int SOk = 0;
    private const int CopyEngineEUserCancelled = unchecked((int)0x80270000);
    private const int CopyEngineEAccessDeniedSrc = unchecked((int)0x80270021);
    private const int CopyEngineEAccessDeniedDest = unchecked((int)0x80270022);
    private const int CopyEngineESharingViolationSrc = unchecked((int)0x80270027);
    private const int CopyEngineESharingViolationDest = unchecked((int)0x80270028);
    private const int CopyEngineERecycleUnknownError = unchecked((int)0x80270035);
    private const int CopyEngineERecycleForceNuke = unchecked((int)0x80270036);
    private const int CopyEngineERecycleSizeTooBig = unchecked((int)0x80270037);
    private const int CopyEngineERecyclePathTooLong = unchecked((int)0x80270038);
    private const int CopyEngineERecycleBinNotFound = unchecked((int)0x8027003A);
    private const int CopyEngineEAccessDeniedReadOnly = unchecked((int)0x8027003F);

    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);
    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultSharingViolation = unchecked((int)0x80070020);
    private const int HResultLockViolation = unchecked((int)0x80070021);
    private const int HResultCancelled = unchecked((int)0x800704C7);
    private const int HResultFilenameExcedRange = unchecked((int)0x800700CE);
    private const int HResultDiskFull = unchecked((int)0x80070070);

    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    public static Task<RecycleBatchResult> RecycleBatchAsync(
        IReadOnlyList<string> paths,
        nint ownerWindow,
        Func<RecycleFailureInfo, Task<RecycleFailureAction>>? onFailure,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return Task.FromResult(new RecycleBatchResult([], [], Canceled: false));
        }

        if (paths.FirstOrDefault(WindowsPaths.HasTrimmedSegment) is { } trimmedPath)
        {
            throw new IOException($"The name ends with a dot or space, which the Recycle Bin cannot handle safely: {trimmedPath}");
        }

        var normalized = paths.Select(ScanPaths.Normalize).ToArray();
        foreach (var path in normalized)
        {
            if (WindowsPaths.IsVolumeRoot(path))
            {
                throw new InvalidOperationException($"DiskLoom never deletes or moves a drive or volume root: {path}");
            }
        }

        var completion = new TaskCompletionSource<RecycleBatchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var path in normalized)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (WindowsPaths.FindContainedVolumeRoot(path) is { } nestedVolume)
                    {
                        throw new InvalidOperationException($"DiskLoom never deletes or moves a drive or volume root: {nestedVolume}");
                    }
                }

                var result = RunRecycleBatchOnSta(normalized, ownerWindow, onFailure, cancellationToken);
                completion.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                completion.TrySetResult(new RecycleBatchResult([], [], Canceled: true));
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "DiskLoom silent recycle"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static RecycleBatchResult RunRecycleBatchOnSta(
        string[] topLevelPaths,
        nint ownerWindow,
        Func<RecycleFailureInfo, Task<RecycleFailureAction>>? onFailure,
        CancellationToken cancellationToken)
    {
        var state = new RecycleSessionState(ownerWindow, onFailure, cancellationToken);
        var topLevelResults = ExecuteIFileOperationBatch(topLevelPaths, ownerWindow, cancellationToken);
        var recycledTopLevel = new List<string>(topLevelPaths.Length);

        foreach (var outcome in topLevelResults)
        {
            if (outcome.Succeeded && !EntryExists(outcome.Path))
            {
                recycledTopLevel.Add(outcome.Path);
            }
        }

        foreach (var outcome in topLevelResults)
        {
            if (outcome.Succeeded && !EntryExists(outcome.Path))
            {
                continue;
            }

            if (state.Canceled || cancellationToken.IsCancellationRequested)
            {
                state.Canceled = true;
                break;
            }

            if (!outcome.Completed)
            {
                // The batch stopped early before reaching this item; try it directly now.
                var single = ExecuteSingle(outcome.Path, ownerWindow, cancellationToken);
                if (single.Succeeded && !EntryExists(outcome.Path))
                {
                    recycledTopLevel.Add(outcome.Path);
                    continue;
                }
                if (HandleFailedEntry(outcome.Path, single.HResult, state))
                {
                    recycledTopLevel.Add(outcome.Path);
                }
                continue;
            }

            if (HandleFailedEntry(outcome.Path, outcome.HResult, state))
            {
                recycledTopLevel.Add(outcome.Path);
            }
        }

        return new RecycleBatchResult(recycledTopLevel, state.Failures, state.Canceled);
    }

    private static bool HandleFailedEntry(string path, int hresult, RecycleSessionState state)
    {
        if (state.Canceled || state.CancellationToken.IsCancellationRequested)
        {
            state.Canceled = true;
            return false;
        }

        var kind = ClassifyFailure(hresult);
        if (CanDescendIntoDirectory(path, kind))
        {
            return RecycleDirectoryChildren(path, state);
        }

        return HandleLeafFailure(path, hresult, kind, state);
    }

    private static bool RecycleDirectoryChildren(string directoryPath, RecycleSessionState state)
    {
        var extended = WindowsPaths.ToNormalizedExtended(directoryPath);
        string[] children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(extended)
                .Select(WindowsPaths.StripExtendedPrefix)
                .ToArray();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            var hr = exception.HResult != 0 ? exception.HResult : HResultAccessDenied;
            return HandleLeafFailure(directoryPath, hr, ClassifyFailure(hr), state);
        }

        var safeChildren = new List<string>(children.Length);
        foreach (var child in children)
        {
            if (state.Canceled || state.CancellationToken.IsCancellationRequested)
            {
                state.Canceled = true;
                return false;
            }

            if (WindowsPaths.HasTrimmedSegment(child))
            {
                var trimmedInfo = new RecycleFailureInfo(
                    child,
                    RecycleFailureKind.Other,
                    HResultAccessDenied,
                    $"The name ends with a dot or space, which the Recycle Bin cannot handle safely: {child}",
                    [],
                    CanRetry: false);
                HandleUnretriableFailure(trimmedInfo, state);
                continue;
            }

            if (WindowsPaths.IsVolumeRoot(child))
            {
                var volumeInfo = new RecycleFailureInfo(
                    child,
                    RecycleFailureKind.AccessDenied,
                    HResultAccessDenied,
                    $"DiskLoom never deletes or moves a drive or volume root: {child}",
                    [],
                    CanRetry: false);
                HandleUnretriableFailure(volumeInfo, state);
                continue;
            }

            safeChildren.Add(child);
        }

        if (safeChildren.Count > 0)
        {
            var childResults = ExecuteIFileOperationBatch(safeChildren, state.OwnerWindow, state.CancellationToken);
            foreach (var outcome in childResults)
            {
                if (state.Canceled || state.CancellationToken.IsCancellationRequested)
                {
                    state.Canceled = true;
                    return false;
                }

                if (outcome.Succeeded && !EntryExists(outcome.Path))
                {
                    continue;
                }

                var effectiveHr = outcome.HResult;
                if (!outcome.Completed)
                {
                    var single = ExecuteSingle(outcome.Path, state.OwnerWindow, state.CancellationToken);
                    if (single.Succeeded && !EntryExists(outcome.Path))
                    {
                        continue;
                    }
                    effectiveHr = single.HResult;
                }

                _ = HandleFailedEntry(outcome.Path, effectiveHr, state);
            }
        }

        if (state.Canceled || state.CancellationToken.IsCancellationRequested)
        {
            state.Canceled = true;
            return false;
        }

        // If all children were recycled, try recycling the now-empty directory itself.
        if (!DirectoryHasEntries(extended))
        {
            var retryDir = ExecuteSingle(directoryPath, state.OwnerWindow, state.CancellationToken);
            if (retryDir.Succeeded && !EntryExists(directoryPath))
            {
                return true;
            }
            return HandleLeafFailure(directoryPath, retryDir.HResult, ClassifyFailure(retryDir.HResult), state);
        }

        return false;
    }

    private static bool HandleLeafFailure(string path, int hresult, RecycleFailureKind kind, RecycleSessionState state)
    {
        var currentHr = hresult;
        var currentKind = kind;
        while (true)
        {
            if (state.Canceled || state.CancellationToken.IsCancellationRequested)
            {
                state.Canceled = true;
                return false;
            }

            var locking = currentKind is RecycleFailureKind.InUse or RecycleFailureKind.Other
                ? GetLockingProcesses(path)
                : [];
            if (locking.Count > 0 && currentKind == RecycleFailureKind.Other)
            {
                currentKind = RecycleFailureKind.InUse;
            }

            var info = new RecycleFailureInfo(path, currentKind, currentHr, DescribeFailure(path, currentKind, currentHr, locking), locking);
            if (state.OnFailure is null || state.SkipAll)
            {
                state.Failures.Add(info);
                return false;
            }

            var action = state.OnFailure(info).GetAwaiter().GetResult();
            switch (action)
            {
                case RecycleFailureAction.Cancel:
                    state.Canceled = true;
                    state.Failures.Add(info);
                    return false;
                case RecycleFailureAction.SkipAll:
                    state.SkipAll = true;
                    state.Failures.Add(info);
                    return false;
                case RecycleFailureAction.Skip:
                    state.Failures.Add(info);
                    return false;
                case RecycleFailureAction.Retry:
                {
                    var retried = ExecuteSingle(path, state.OwnerWindow, state.CancellationToken);
                    if (retried.Succeeded && !EntryExists(path))
                    {
                        return true;
                    }
                    currentHr = retried.HResult;
                    currentKind = ClassifyFailure(currentHr);
                    if (CanDescendIntoDirectory(path, currentKind))
                    {
                        return RecycleDirectoryChildren(path, state);
                    }
                    break;
                }
            }
        }
    }

    private static void HandleUnretriableFailure(RecycleFailureInfo info, RecycleSessionState state)
    {
        if (state.OnFailure is null || state.SkipAll)
        {
            state.Failures.Add(info);
            return;
        }

        var action = state.OnFailure(info).GetAwaiter().GetResult();
        if (action == RecycleFailureAction.Cancel)
        {
            state.Canceled = true;
        }
        else if (action == RecycleFailureAction.SkipAll)
        {
            state.SkipAll = true;
        }
        state.Failures.Add(info);
    }

    private static BatchItemOutcome ExecuteSingle(string path, nint ownerWindow, CancellationToken cancellationToken) =>
        ExecuteIFileOperationBatch([path], ownerWindow, cancellationToken)[0];

    private static BatchItemOutcome[] ExecuteIFileOperationBatch(
        IReadOnlyList<string> paths,
        nint ownerWindow,
        CancellationToken cancellationToken)
    {
        var outcomes = new BatchItemOutcome[paths.Count];
        var sinks = new ItemProgressSink?[paths.Count];
        var fileOperation = (IFileOperation)new FileOperationClass();
        var queuedCount = 0;
        try
        {
            var flagsHr = fileOperation.SetOperationFlags(RecycleFlags);
            if (flagsHr < 0)
            {
                Marshal.ThrowExceptionForHR(flagsHr);
            }
            if (ownerWindow != 0)
            {
                fileOperation.SetOwnerWindow(ownerWindow);
            }

            for (var index = 0; index < paths.Count; index++)
            {
                var path = paths[index];
                var iid = IidShellItem;
                var createHr = SHCreateItemFromParsingName(path, 0, ref iid, out var shellItem);
                if (createHr == HResultFileNotFound || createHr == HResultPathNotFound)
                {
                    outcomes[index] = new BatchItemOutcome(path, Completed: true, Succeeded: true, SOk);
                    continue;
                }
                if (createHr < 0 || shellItem is null)
                {
                    outcomes[index] = new BatchItemOutcome(path, Completed: true, Succeeded: false, createHr);
                    continue;
                }

                try
                {
                    var sink = new ItemProgressSink(cancellationToken);
                    var deleteHr = fileOperation.DeleteItem(shellItem, sink);
                    if (deleteHr < 0)
                    {
                        outcomes[index] = new BatchItemOutcome(path, Completed: true, Succeeded: false, deleteHr);
                    }
                    else
                    {
                        sinks[index] = sink;
                        queuedCount++;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(shellItem);
                }
            }

            var performHr = queuedCount > 0 ? fileOperation.PerformOperations() : SOk;
            for (var index = 0; index < paths.Count; index++)
            {
                if (sinks[index] is not { } sink)
                {
                    continue;
                }

                if (sink.HasResult)
                {
                    var gone = !EntryExists(paths[index]);
                    var hr = sink.HResult;
                    if (!gone && hr >= 0)
                    {
                        hr = hr != SOk ? hr : unchecked((int)0x80004005);
                    }
                    outcomes[index] = new BatchItemOutcome(paths[index], Completed: true, Succeeded: gone, hr);
                }
                else
                {
                    var gone = !EntryExists(paths[index]);
                    outcomes[index] = new BatchItemOutcome(
                        paths[index],
                        Completed: gone,
                        Succeeded: gone,
                        gone ? SOk : (performHr < 0 ? performHr : unchecked((int)0x80004005)));
                }
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(fileOperation);
        }

        return outcomes;
    }

    private static bool CanDescendIntoDirectory(string path, RecycleFailureKind kind)
    {
        if (kind is RecycleFailureKind.RecycleBinUnavailable or RecycleFailureKind.TooLargeForRecycleBin or RecycleFailureKind.PathTooLong)
        {
            return false;
        }

        try
        {
            var extended = WindowsPaths.ToNormalizedExtended(path);
            var attributes = File.GetAttributes(extended);
            return (attributes & FileAttributes.Directory) != 0 &&
                   !WindowsPaths.IsNonCloudReparsePoint(extended, attributes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool EntryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(WindowsPaths.ToNormalizedExtended(path));
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool DirectoryHasEntries(string extendedPath)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(extendedPath).Any();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static RecycleFailureKind ClassifyFailure(int hresult) => hresult switch
    {
        CopyEngineESharingViolationSrc or CopyEngineESharingViolationDest or HResultSharingViolation or HResultLockViolation
            => RecycleFailureKind.InUse,
        CopyEngineEAccessDeniedSrc or CopyEngineEAccessDeniedDest or CopyEngineEAccessDeniedReadOnly or HResultAccessDenied
            => RecycleFailureKind.AccessDenied,
        CopyEngineERecycleBinNotFound or CopyEngineERecycleForceNuke
            => RecycleFailureKind.RecycleBinUnavailable,
        CopyEngineERecycleSizeTooBig or HResultDiskFull
            => RecycleFailureKind.TooLargeForRecycleBin,
        CopyEngineERecyclePathTooLong or HResultFilenameExcedRange
            => RecycleFailureKind.PathTooLong,
        _ => RecycleFailureKind.Other
    };

    private static string DescribeFailure(string path, RecycleFailureKind kind, int hresult, IReadOnlyList<string> lockingProcesses)
    {
        if (lockingProcesses.Count > 0)
        {
            return $"The item is open in {string.Join(", ", lockingProcesses)}: {path}";
        }

        return kind switch
        {
            RecycleFailureKind.InUse => $"The item is in use by another process: {path}",
            RecycleFailureKind.AccessDenied => $"Access to the item was denied: {path}",
            RecycleFailureKind.RecycleBinUnavailable => $"The Recycle Bin is not available for this drive: {path}",
            RecycleFailureKind.TooLargeForRecycleBin => $"The item is too large for the Recycle Bin: {path}",
            RecycleFailureKind.PathTooLong => $"The path is too long for the Recycle Bin: {path}",
            _ => $"{new Win32Exception(hresult).Message}: {path}"
        };
    }

    public static IReadOnlyList<string> GetLockingProcesses(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        uint handle = 0;
        var sessionStarted = false;
        try
        {
            var sessionKey = new char[CchRmSessionKey + 1];
            if (RmStartSession(out handle, 0, sessionKey) != 0)
            {
                return [];
            }
            sessionStarted = true;

            string[] resources = [path];
            if (RmRegisterResources(handle, (uint)resources.Length, resources, 0, null, 0, null) != 0)
            {
                return [];
            }

            uint needed = 0;
            uint count = 0;
            uint rebootReasons = 0;
            var status = RmGetList(handle, out needed, ref count, null, ref rebootReasons);
            if (status != ErrorMoreData || needed == 0)
            {
                return [];
            }

            var processInfo = new RmProcessInfo[needed];
            count = needed;
            if (RmGetList(handle, out needed, ref count, processInfo, ref rebootReasons) != 0)
            {
                return [];
            }

            var names = new List<string>((int)count);
            for (var index = 0; index < count; index++)
            {
                var name = processInfo[index].AppName;
                if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }
            return names;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return [];
        }
        finally
        {
            if (sessionStarted)
            {
                _ = RmEndSession(handle);
            }
        }
    }

    private sealed class RecycleSessionState(
        nint ownerWindow,
        Func<RecycleFailureInfo, Task<RecycleFailureAction>>? onFailure,
        CancellationToken cancellationToken)
    {
        public nint OwnerWindow { get; } = ownerWindow;
        public Func<RecycleFailureInfo, Task<RecycleFailureAction>>? OnFailure { get; } = onFailure;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public List<RecycleFailureInfo> Failures { get; } = [];
        public bool SkipAll { get; set; }
        public bool Canceled { get; set; }
    }

    private readonly record struct BatchItemOutcome(string Path, bool Completed, bool Succeeded, int HResult);

    private sealed class ItemProgressSink(CancellationToken cancellationToken) : IFileOperationProgressSink
    {
        public bool HasResult { get; private set; }
        public int HResult { get; private set; }

        public int StartOperations() => cancellationToken.IsCancellationRequested ? CopyEngineEUserCancelled : SOk;
        public int FinishOperations(int hrResult) => SOk;
        public int PreRenameItem(uint dwFlags, IShellItem? psiItem, string? pszNewName) => SOk;
        public int PostRenameItem(uint dwFlags, IShellItem? psiItem, string pszNewName, int hrRename, IShellItem? psiNewlyCreated) => SOk;
        public int PreMoveItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName) => SOk;
        public int PostMoveItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName, int hrMove, IShellItem? psiNewlyCreated) => SOk;
        public int PreCopyItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName) => SOk;
        public int PostCopyItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated) => SOk;

        public int PreDeleteItem(uint dwFlags, IShellItem? psiItem) =>
            cancellationToken.IsCancellationRequested ? CopyEngineEUserCancelled : SOk;

        public int PostDeleteItem(uint dwFlags, IShellItem? psiItem, int hrDelete, IShellItem? psiNewlyCreated)
        {
            HasResult = true;
            HResult = hrDelete;
            return cancellationToken.IsCancellationRequested ? CopyEngineEUserCancelled : SOk;
        }

        public int PreNewItem(uint dwFlags, IShellItem? psiDestinationFolder, string? pszNewName) => SOk;
        public int PostNewItem(uint dwFlags, IShellItem? psiDestinationFolder, string? pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem) => SOk;
        public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => cancellationToken.IsCancellationRequested ? CopyEngineEUserCancelled : SOk;
        public int ResetTimer() => SOk;
        public int PauseTimer() => SOk;
        public int ResumeTimer() => SOk;
    }

    [ComImport]
    [Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperationClass;

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(nint popd);
        [PreserveSig] int SetProperties(nint pproparray);
        [PreserveSig] int SetOwnerWindow(nint hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IFileOperationProgressSink? pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }

    [ComImport]
    [Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint dwFlags, IShellItem? psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostRenameItem(uint dwFlags, IShellItem? psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrRename, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreMoveItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostMoveItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrMove, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreCopyItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostCopyItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IShellItem? psiItem);
        [PreserveSig] int PostDeleteItem(uint dwFlags, IShellItem? psiItem, int hrDelete, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreNewItem(uint dwFlags, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostNewItem(uint dwFlags, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem);
        [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out nint ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        nint pbc,
        ref Guid riid,
        out IShellItem? ppv);

    private const int ErrorMoreData = 234;
    private const int CchRmSessionKey = 32;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
        public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
        public string ServiceShortName;
        public uint ApplicationType;
        public uint AppStatus;
        public uint TsSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint sessionHandle, int sessionFlags, [Out] char[] sessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint sessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint sessionHandle,
        uint fileCount,
        string[]? fileNames,
        uint applicationCount,
        RmUniqueProcess[]? applications,
        uint serviceCount,
        string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint sessionHandle,
        out uint procInfoNeeded,
        ref uint procInfoCount,
        [In, Out] RmProcessInfo[]? affectedApps,
        ref uint rebootReasons);
}
