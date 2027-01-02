using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Ores.Net.Runtime.EventSourcing;

namespace Ores.Net.Runtime.Http;

/// <summary>What the program may reach beneath the folder it was started in: for each of
/// these a list of paths, where "*" is everything.</summary>
internal sealed record SourceFileGrants(string Root, IReadOnlyList<string> AllowRead, IReadOnlyList<string> AllowWrite,
    IReadOnlyList<string> DenyRead, IReadOnlyList<string> DenyWrite);

/// <summary>A failure of a file operation. Its message is the name of an FsErrorKind of std.fs.</summary>
internal sealed class SourceFileException(string kind) : Exception(kind);

/// <summary>
/// Whole files as texts, for std.fs. The rules and the errors are those of
/// native/src/host_fs_broker.c and AttoHostFileTextV1.hpp in atto-source.llvm, which the
/// native compilers and every TenantVM use: change them together.
///
/// The kernel keeps each path beneath the root folder, in one step: with openat2 on
/// Linux and O_RESOLVE_BENEATH on macOS. There is no fallback without that.
/// </summary>
internal sealed unsafe partial class SourceFileBroker : IDisposable
{
    internal const int MaximumBytes = 1_048_576;
    private const int PathLimit = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly bool Darwin = OperatingSystem.IsMacOS();
    private static readonly bool Arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private const int NotPermitted = 1, NoEntry = 2, Interrupted = 4, InputOutput = 5, NoMemory = 12, NoAccess = 13,
        Exists = 17, CrossDevice = 18, NotDirectory = 20, IsDirectory = 21, Invalid = 22, TooBig = 27, NoSpace = 28, ReadOnlySystem = 30;
    private static readonly int Loop = Darwin ? 62 : 40, NameTooLong = Darwin ? 63 : 36, Quota = Darwin ? 69 : 122;
    private const int NotCapable = 107; // macOS

    private const int WriteOnly = 1;
    private static readonly int DirectoryFlag = Darwin ? 0x100000 : Arm ? 0x4000 : 0x10000;
    private static readonly int NoFollow = Darwin ? 0x100 : Arm ? 0x8000 : 0x20000;
    private static readonly int NonBlocking = Darwin ? 0x4 : 0x800;
    private static readonly int CloseOnExec = Darwin ? 0x1000000 : 0x80000;
    private static readonly int Create = Darwin ? 0x200 : 0x40;
    private static readonly int Exclusive = Darwin ? 0x800 : 0x80;
    private const int Beneath = 0x1000, NoFollowAny = 0x20000000; // macOS

    private readonly SafeFileHandle _root;
    private readonly ulong _rootDevice;
    private readonly byte[]?[] _allowRead, _allowWrite, _denyRead, _denyWrite; // null is everything

    internal SourceFileBroker(SourceFileGrants grants)
    {
        if (!Darwin && !OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw new PlatformNotSupportedException("Source files need Linux or macOS on x86-64 or arm64");
        _allowRead = Scopes(grants.AllowRead, deny: false);
        _allowWrite = Scopes(grants.AllowWrite, deny: false);
        _denyRead = Scopes(grants.DenyRead, deny: true);
        _denyWrite = Scopes(grants.DenyWrite, deny: true);
        int root;
        fixed (byte* name = Terminated(grants.Root)) root = OpenAt(-1, name, DirectoryFlag | NoFollow | CloseOnExec);
        if (root < 0) throw new IOException("Cannot open the folder of the program: error " + Marshal.GetLastPInvokeError());
        _root = new SafeFileHandle(root, ownsHandle: true);
        try
        {
            if (Inspect(_root) is not { IsDirectory: true } folder) throw new IOException("The program was not started in a folder");
            _rootDevice = folder.Device;
            if (!Confines()) throw new PlatformNotSupportedException("This kernel cannot keep a path beneath a folder");
        }
        catch { _root.Dispose(); throw; }
    }

    public void Dispose() => _root.Dispose();

    /// <summary>The whole file, which is at most 1 MiB of valid UTF-8.</summary>
    internal string ReadText(string path)
    {
        byte[] name = PlainPath(path);
        Authorize(name, _allowRead, _denyRead);
        // A pipe without a writer must not hold up the open; it is refused below.
        using SafeFileHandle file = OpenBeneath(name, NonBlocking, NoFollow);
        FileFacts facts = Inspect(file);
        if (!facts.IsRegular || facts.Links != 1 || facts.Size < 0) throw Failure(facts.IsDirectory ? IsDirectory : NoAccess);
        if (facts.Size > MaximumBytes) throw Failure(TooBig);
        // One byte more than the size shows that the file did not grow.
        byte[] bytes = new byte[(int)facts.Size + 1];
        int length = 0;
        while (true)
        {
            if (length == bytes.Length)
            {
                if (length > MaximumBytes) throw Failure(TooBig);
                Array.Resize(ref bytes, Math.Min(MaximumBytes + 1, length * 2));
            }
            nint count;
            fixed (byte* into = &bytes[length]) count = Read(Number(file), into, bytes.Length - length);
            if (count == 0) break;
            if (count > 0) length += (int)count;
            else if (Marshal.GetLastPInvokeError() is not Interrupted and var error) throw Failure(error);
        }
        if (length > MaximumBytes) throw Failure(TooBig);
        try { return StrictUtf8.GetString(bytes, 0, length); }
        catch (DecoderFallbackException) { throw new SourceFileException("invalid_utf8"); }
    }

    /// <summary>Replaces the whole file, or changes nothing. Its folder has to exist.</summary>
    internal void WriteText(string path, string text)
    {
        byte[] name = PlainPath(path);
        if (text.Length > MaximumBytes || Utf8(text) is not { Length: <= MaximumBytes } bytes) throw new SourceFileException("resource_limit");
        Authorize(name, _allowWrite, _denyWrite);
        int slash = Array.LastIndexOf(name, (byte)'/');
        SafeFileHandle folder = slash < 0 ? _root : OpenBeneath(name[..slash], DirectoryFlag, 0);
        try { Replace(Number(folder), name[(slash + 1)..], bytes); }
        finally { if (slash >= 0) folder.Dispose(); }
        GC.KeepAlive(folder);
    }

    // The new text goes to a file next to the old one, which then takes its name. So
    // others see the old text or the new one, and another name of the old file keeps its text.
    private static void Replace(int folder, byte[] leaf, byte[] text)
    {
        byte[] name = [.. leaf, 0];
        byte* facts = stackalloc byte[256];
        int found;
        fixed (byte* at = name) found = FstatAt(folder, at, facts, Darwin ? 0x20 : 0x100);
        if (found == 0)
        {
            FileFacts old = Facts(facts);
            if (!old.IsRegular || old.Links != 1) throw Failure(old.IsDirectory ? IsDirectory : NoAccess);
        }
        else if (Marshal.GetLastPInvokeError() is not NoEntry and var error) throw Failure(error);

        byte[] made = [];
        int file = -1, reason = 0;
        for (int attempt = 0; attempt < 4 && file < 0; attempt++)
        {
            made = [.. Encoding.ASCII.GetBytes(".atto-t-" + RandomNumberGenerator.GetHexString(32, lowercase: true)), 0];
            fixed (byte* at = made) file = CreateAt(folder, at);
            if (file < 0 && (reason = Marshal.GetLastPInvokeError()) != Exists) break;
        }
        if (file < 0) throw Failure(reason);
        reason = WriteAll(file, text);
        if (reason == 0 && Fsync(file) != 0) reason = Marshal.GetLastPInvokeError();
        if (Close(file) != 0 && reason == 0) reason = Marshal.GetLastPInvokeError();
        fixed (byte* from = made, to = name)
        {
            if (reason == 0 && RenameAt(folder, from, folder, to) != 0) reason = Marshal.GetLastPInvokeError();
            if (reason != 0) _ = UnlinkAt(folder, from, 0);
        }
        if (reason != 0) throw Failure(reason);
    }

    private static int WriteAll(int file, byte[] text)
    {
        for (int done = 0; done < text.Length;)
        {
            nint count;
            fixed (byte* from = &text[done]) count = Write(file, from, text.Length - done);
            if (count > 0) done += (int)count;
            else if (count == 0) return InputOutput;
            else if (Marshal.GetLastPInvokeError() is not Interrupted and var error) return error;
        }
        return 0;
    }

    private SafeFileHandle OpenBeneath(byte[] path, int flags, int linuxFlags)
    {
        int opened;
        fixed (byte* name = Terminated(path))
        {
            if (Darwin) opened = OpenAt(Number(_root), name, flags | CloseOnExec | Beneath | NoFollowAny);
            else
            {
                // RESOLVE_NO_XDEV, NO_MAGICLINKS, NO_SYMLINKS and BENEATH. NO_SYMLINKS refuses a link by
                // itself: with O_NOFOLLOW a link to a folder would be "not a directory", as if nothing were there.
                ulong* how = stackalloc ulong[] { (uint)(flags | linuxFlags | CloseOnExec), 0, 1 | 2 | 4 | 8 };
                opened = (int)SystemCall(437, Number(_root), name, how, 24);
            }
        }
        if (opened < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            throw Failure(Darwin && error == NotCapable ? CrossDevice : error);
        }
        var file = new SafeFileHandle(opened, ownsHandle: true);
        if (!Darwin || Inspect(file).Device == _rootDevice) return file;
        file.Dispose();
        throw Failure(CrossDevice);
    }

    // A kernel that does not know a flag of open ignores it, so ask for what it must
    // refuse. An old Linux has no openat2 at all, which fails each operation.
    private bool Confines()
    {
        if (!Darwin) return true;
        int opened;
        fixed (byte* up = Terminated("..")) opened = OpenAt(Number(_root), up, DirectoryFlag | CloseOnExec | Beneath);
        if (opened < 0) return Marshal.GetLastPInvokeError() == NotCapable;
        _ = Close(opened);
        return false;
    }

    private static byte[] PlainPath(string path)
    {
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (path.Length >= PathLimit) throw Failure(Invalid);
        return Utf8(path);
    }

    private static void Authorize(byte[] path, byte[]?[] allow, byte[]?[] deny)
    {
        if (!IsPath(path)) throw Failure(Invalid);
        if (!Array.Exists(allow, scope => scope is null || Covers(scope, path, fold: false)) ||
            deny.Length != 0 && Darwin && !Ascii.IsValid(path) ||
            Array.Exists(deny, scope => scope is null || Covers(scope, path, fold: true)))
            throw Failure(NoAccess);
    }

    // A denied path errs on the side of denying, as the file system may not tell apart
    // what an exact comparison does.
    private static bool Covers(byte[] scope, byte[] path, bool fold)
    {
        if (path.Length < scope.Length || path.Length > scope.Length && path[scope.Length] != '/') return false;
        ReadOnlySpan<byte> start = path.AsSpan(0, scope.Length);
        return start.SequenceEqual(scope) || fold && SameLetters(start, scope);
    }

    private static bool SameLetters(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        static int Lower(byte letter) => letter is >= (byte)'A' and <= (byte)'Z' ? letter + 32 : letter;
        for (int at = 0; at < a.Length; at++) if (Lower(a[at]) != Lower(b[at])) return false;
        return true;
    }

    private static bool IsPath(byte[] text)
    {
        if (text.Length is 0 or >= PathLimit || text[0] is (byte)'/' or (byte)'-') return false;
        int start = 0;
        for (int at = 0; at <= text.Length; at++)
        {
            if (at < text.Length)
            {
                byte letter = text[at];
                if (letter is < 32 or 127 or (byte)'\\' or (byte)':') return false;
                if (letter != '/') continue;
            }
            int length = at - start;
            if (length == 0 || length == 1 && text[start] == '.' || length == 2 && text[start] == '.' && text[start + 1] == '.') return false;
            start = at + 1;
        }
        return true;
    }

    private static byte[]?[] Scopes(IReadOnlyList<string> lines, bool deny)
    {
        var scopes = new byte[]?[lines.Count];
        int total = 0;
        for (int at = 0; at < scopes.Length; at++)
        {
            if (lines[at] == "*") { total += 2; continue; }
            byte[] scope = scopes[at] = Encoding.UTF8.GetBytes(lines[at]);
            total += scope.Length + 1;
            // macOS finds a file under other spellings of its name, so there such a denial would promise too much.
            if (!IsPath(scope) || deny && Darwin && !Ascii.IsValid(scope))
                throw new ArgumentException("Not a path that a file permission can name: " + lines[at]);
        }
        return total <= PathLimit ? scopes : throw new ArgumentException("The paths of a file permission are too long together");
    }

    private static SourceFileException Failure(int error) => new(
        error is NoEntry or NotDirectory ? "not_found"
        : error == Invalid || error == NameTooLong ? "invalid_path"
        : error == IsDirectory ? "not_file"
        : error is NoAccess or NotPermitted or CrossDevice or ReadOnlySystem || error == Loop ? "permission_denied"
        : error is TooBig or NoSpace or NoMemory || error == Quota ? "resource_limit"
        : "io_error");

    private static byte[] Utf8(string text)
    {
        // A string of a program is always valid. One that is not has no bytes to write.
        try { return StrictUtf8.GetBytes(text); }
        catch (EncoderFallbackException) { throw new SourceFileException("invalid_utf8"); }
    }

    private static byte[] Terminated(string text) => Terminated(Encoding.UTF8.GetBytes(text));
    private static byte[] Terminated(byte[] text) => [.. text, 0];
    private static int Number(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private readonly record struct FileFacts(uint Mode, ulong Links, ulong Device, long Size)
    {
        internal bool IsRegular => (Mode & 0xF000) == 0x8000;
        internal bool IsDirectory => (Mode & 0xF000) == 0x4000;
    }

    private static FileFacts Inspect(SafeFileHandle file)
    {
        byte* data = stackalloc byte[256];
        return Fstat(Number(file), data) == 0 ? Facts(data) : throw Failure(Marshal.GetLastPInvokeError());
    }

    // The layouts of struct stat, as in SourceReadFile.Identify.
    private static FileFacts Facts(byte* data) => Darwin
        ? new(*(ushort*)(data + 4), *(ushort*)(data + 6), *(uint*)data, *(long*)(data + 96))
        : Arm ? new(*(uint*)(data + 16), *(uint*)(data + 20), *(ulong*)data, *(long*)(data + 48))
        : new(*(uint*)(data + 24), *(ulong*)(data + 16), *(ulong*)data, *(long*)(data + 48));

    private static int CreateAt(int folder, byte* name)
    {
        const int OwnerOnly = 0x180; // 0600
        int flags = WriteOnly | Create | Exclusive | CloseOnExec | NoFollow;
        // openat takes its mode as a variable argument, which Apple passes on the stack on
        // arm64: behind the eight arguments that fill the registers.
        return Darwin && Arm ? OpenAtOnStack(folder, name, flags, 0, 0, 0, 0, 0, OwnerOnly) : OpenAtWithMode(folder, name, flags, OwnerOnly);
    }

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static partial int OpenAt(int folder, byte* path, int flags);
    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static partial int OpenAtWithMode(int folder, byte* path, int flags, int mode);
    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static partial int OpenAtOnStack(int folder, byte* path, int flags, nint a, nint b, nint c, nint d, nint e, long mode);
    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial nint SystemCall(nint number, nint folder, byte* path, ulong* how, nint size);
    // Intel Macs keep the record of an older system under the plain name.
    private static int Fstat(int file, byte* data) => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? FstatOnIntelMac(file, data) : FstatPlain(file, data);
    [LibraryImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static partial int FstatPlain(int file, byte* data);
    [LibraryImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static partial int FstatOnIntelMac(int file, byte* data);
    private static int FstatAt(int folder, byte* path, byte* data, int flags) => Darwin && !Arm
        ? FstatAtOnIntelMac(folder, path, data, flags) : FstatAtPlain(folder, path, data, flags);
    [LibraryImport("libc", EntryPoint = "fstatat", SetLastError = true)]
    private static partial int FstatAtPlain(int folder, byte* path, byte* data, int flags);
    [LibraryImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)]
    private static partial int FstatAtOnIntelMac(int folder, byte* path, byte* data, int flags);
    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(int file, byte* into, nint length);
    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint Write(int file, byte* from, nint length);
    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int file);
    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int file);
    [LibraryImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static partial int RenameAt(int fromFolder, byte* from, int toFolder, byte* to);
    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static partial int UnlinkAt(int folder, byte* path, int flags);
}

/// <summary>
/// The files and the event-sourced actors of one program. One thread at a time does all the
/// work, one piece after the other, so that no carrier waits for a disk. It starts with a
/// request and ends when there is nothing to do, so nothing blocks to wait for work.
/// </summary>
internal sealed class SourceFiles : IAsyncDisposable
{
    /// <summary>Commands for actors that are stored together at most.</summary>
    private const int MostTogether = 256;
    /// <summary>How often a program looks for transfers between journals that another one has left open.</summary>
    private const int LookMilliseconds = 5_000;

    private sealed class Work
    {
        /// <summary>Something to do with files, or else a command for actors.</summary>
        internal Func<SourceFileBroker, string>? Run { get; init; }
        internal byte[] Request { get; init; } = [];
        /// <summary>When to stop trying, if another program has an actor.</summary>
        internal long? GiveUp { get; set; }
        internal TaskCompletionSource<string> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Fail(string why) => Done.TrySetException(GuestResults.Throw(new GuestError("IoError", why)));
    }

    private readonly Queue<Work> _queue = new(); // also the lock for everything here
    private readonly PriorityQueue<Work, long> _later = new(); // commands for actors that another program has
    private EventSourcedCallsV1? _actors;
    private Timer? _timer; // for what has to be done later
    private long _look = long.MaxValue; // when to look for open transfers
    private SourceFileBroker? _broker;
    private TaskCompletionSource? _running; // completes when the present thread has no more to do
    private bool _opened, _closing;

    /// <summary>Call this before the program starts. The caller disposes <paramref name="actors"/> after this.</summary>
    internal void Use(EventSourcedCallsV1 actors)
    {
        lock (_queue)
        {
            _actors = actors;
            _timer = new(_ => { lock (_queue) if (!_closing) Start(); });
            if (!actors.Several) return;
            // Transfers that an earlier program left open also end if this one sends no command.
            _look = 0;
            Start();
        }
    }

    /// <summary>Waits without holding a thread. Once the caller is cancelled, work that has not
    /// begun is never done, and work that has begun is finished.</summary>
    internal Task<string> RunAsync(Func<SourceFileBroker, string> run, CancellationToken cancellation) =>
        RunAsync(new Work { Run = run }, cancellation);

    /// <summary>Sends the text of a request to the actors. The same rules as for files.</summary>
    internal async Task<string> CallAsync(string request, CancellationToken cancellation)
    {
        if (_actors is null)
            throw GuestResults.Throw(new GuestError("IoError", "start the program with --journal PATH, which keeps its actors"));
        return await RunAsync(new Work { Request = EventSourcedNativeV1.Utf8.GetBytes(request) }, cancellation);
    }

    private async Task<string> RunAsync(Work work, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_queue)
        {
            if (_closing) throw new OperationCanceledException("The program has ended");
            if (!_opened && work.Run is not null)
            {
                SourceFileGrants grants = SourceProcessLaunch.Files;
                // A program that was granted nothing may be started from a folder it cannot open.
                if (grants.AllowRead.Count + grants.AllowWrite.Count != 0) _broker = new(grants);
                _opened = true;
            }
            _queue.Enqueue(work);
            Start();
        }
        using var registration = cancellation.Register(() => work.Done.TrySetCanceled(cancellation));
        return await work.Done.Task;
    }

    private void Start()
    {
        if (_running is not null) return;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() => Serve(ended)) { IsBackground = true, Name = "files" }.UnsafeStart();
        _running = ended;
    }

    private void Serve(TaskCompletionSource ended)
    {
        while (Next() is { } works)
        {
            if (works is [{ Run: not null } file]) Do(file);
            else if (works.Count != 0) Call(works);
            else
            {
                _actors!.FinishOpen();
                _look = Environment.TickCount64 + LookMilliseconds + Pause(); // not in step with others
            }
        }
        ended.SetResult();
    }

    /// <summary>One piece of work on files, or commands that came together, or an empty list when it
    /// is time to look for open transfers. Null means that the thread ends.</summary>
    private List<Work>? Next()
    {
        lock (_queue)
        {
            while (true)
            {
                long now = Environment.TickCount64;
                if (!_closing && now >= _look) return [];
                while (_later.TryPeek(out _, out long due) && (_closing || due <= now)) _queue.Enqueue(_later.Dequeue());
                if (_queue.TryDequeue(out Work? first))
                {
                    if (first.Done.Task.IsCompleted) continue; // nobody waits any more, and a write must not happen later
                    List<Work> works = [first];
                    // Work on files keeps its place in the queue.
                    if (first.Run is null)
                        for (int left = _queue.Count; left > 0; left--)
                        {
                            Work work = _queue.Dequeue();
                            if (work.Run is not null || works.Count == MostTogether) _queue.Enqueue(work);
                            else if (!work.Done.Task.IsCompleted) works.Add(work);
                        }
                    return works;
                }
                long next = Math.Min(_look, _later.TryPeek(out _, out long soonest) ? soonest : long.MaxValue);
                if (!_closing && next != long.MaxValue) _timer!.Change(Math.Max(1, next - now), Timeout.Infinite);
                _running = null;
                return null;
            }
        }
    }

    private void Do(Work work)
    {
        try { work.Done.TrySetResult(work.Run!(_broker ?? throw new SourceFileException("permission_denied"))); }
        catch (SourceFileException failure) { work.Fail(failure.Message); }
        catch (OutOfMemoryException) { work.Fail("resource_limit"); }
        catch (Exception failure) { work.Done.TrySetException(failure); }
    }

    private void Call(List<Work> works)
    {
        (string Text, bool Again)[]? answers = null;
        try { answers = _actors!.Run([.. works.Select(work => work.Request)]); }
        catch (OutOfMemoryException) { }
        catch (Exception failure)
        {
            foreach (Work work in works) work.Done.TrySetException(failure);
            return;
        }
        for (int at = 0; at < works.Count; at++)
        {
            Work work = works[at];
            if (answers is null) { work.Fail("resource_limit"); continue; }
            if (answers[at].Again)
            {
                long now = Environment.TickCount64;
                work.GiveUp ??= now + EventSourcedCallsV1.PatienceMilliseconds;
                lock (_queue)
                    if (!_closing && now < work.GiveUp) { _later.Enqueue(work, now + Pause()); continue; }
            }
            work.Done.TrySetResult(answers[at].Text);
        }
    }

    /// <summary>Two programs that want the same actors must not try in step.</summary>
    private static int Pause() => Random.Shared.Next(5, 61);

    /// <summary>Ends when work that has begun is finished.</summary>
    public async ValueTask DisposeAsync()
    {
        Task running;
        lock (_queue)
        {
            _closing = true;
            if (_later.Count != 0) Start(); // one last try
            running = _running?.Task ?? Task.CompletedTask;
        }
        if (_timer is not null) await _timer.DisposeAsync().ConfigureAwait(false);
        await running.ConfigureAwait(false);
        _broker?.Dispose();
    }
}
