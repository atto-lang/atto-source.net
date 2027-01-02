using System.Runtime.InteropServices;

namespace Ores.Net.Runtime.EventSourcing;

/// <summary>
/// The commands of an Atto program to its event-sourced actors, and the answers, as the text
/// that <c>std.distributed.transaction</c> uses. EventSourcedHostV1.h of atto-source.llvm
/// explains the functions. It opens the actors by itself.
///
/// <para>Every method blocks until the data is on disk.</para>
/// </summary>
internal sealed unsafe partial class EventSourcedCallsV1 : IDisposable
{
    private const string Library = "atto_event_sourced", Prefix = "atto_event_sourced_calls_";
    /// <summary>So many actors stay open while nobody uses them.</summary>
    private const int MostOpen = 1024;
    /// <summary>How long a command waits for another program that has one of its actors. That is longer than a lease.</summary>
    internal const int PatienceMilliseconds = 12_000;

    private readonly Lock _lock = new();
    private readonly EventSourcedStoreV1 _store;
    private nint _calls;

    /// <summary>Whether <see cref="FinishOpen"/> has anything to do.</summary>
    public bool Several => _store.Several;

    /// <param name="paths">Files, or folders that each describe a journal on several computers.</param>
    /// <exception cref="EventSourcedExceptionV1">Its code is a sentence for the user.</exception>
    public EventSourcedCallsV1(IReadOnlyList<string> paths, IReadOnlyList<EventSourcedProgramV1> programs)
    {
        _store = Open(paths);
        var error = stackalloc byte[64];
        var addresses = programs.Select(program => program.Address).ToArray();
        fixed (nint* start = addresses) _calls = New(_store.Handle, start, addresses.Length, MostOpen, error);
        if (_calls != 0) return;
        _store.Dispose();
        throw new EventSourcedExceptionV1("cannot use the actors: " + Marshal.PtrToStringUTF8((nint)error));
    }

    private static EventSourcedExceptionV1 NotBuiltIn(string path) =>
        new($"cannot open the journal {path}: it is a folder, and this program was built without ATTO_EVENTLOG, which a journal on several computers needs");

    private static EventSourcedStoreV1 Open(IReadOnlyList<string> paths)
    {
        if (paths.Count == 1)
        {
            var (path, folder) = (paths[0], Directory.Exists(paths[0]));
            try { return folder ? EventSourcedStoreV1.OpenNodes(path) : new(path, "default"); }
            catch (EventSourcedExceptionV1 failure)
            {
                throw failure.Code switch
                {
                    "NOT_BUILT_IN" => NotBuiltIn(path),
                    "ONE_OF_SEVERAL_JOURNALS" => new("cannot use the journals: JOURNAL_ORDER: this is not journal 1 of 1"),
                    _ => new EventSourcedExceptionV1($"cannot open the journal {path}: {failure.Code}"),
                };
            }
        }
        var folders = paths.Count(Directory.Exists);
        if (folders != 0 && folders != paths.Count)
            throw new EventSourcedExceptionV1("cannot use the journals: they must be all files, or all folders");
        // If another program does the same now, this waits for it.
        try { return folders == 0 ? EventSourcedStoreV1.OpenSeveral(paths, "default") : EventSourcedStoreV1.OpenSeveralNodes(paths); }
        catch (EventSourcedExceptionV1 failure) when (failure.Code == "NOT_BUILT_IN") { throw NotBuiltIn(paths[0]); }
        catch (EventSourcedExceptionV1 failure) { throw new EventSourcedExceptionV1("cannot use the journals: " + failure.Code); }
    }

    /// <summary>
    /// Answers all requests, which are UTF-8. Those that come together share disk writes.
    /// <c>Again</c> means that another program has one of the actors. Then nothing is stored, and
    /// the same request can succeed a moment later.
    /// </summary>
    /// <returns>Null if there is not enough memory. Then nobody knows which of them are stored.</returns>
    public (string Text, bool Again)[]? Run(IReadOnlyList<byte[]> requests)
    {
        var all = requests.SelectMany(request => request).ToArray();
        var views = new EventSourcedNativeV1.Bytes[requests.Count];
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_calls == 0, this);
            fixed (byte* text = all)
            fixed (EventSourcedNativeV1.Bytes* list = views)
            {
                var next = text;
                for (var i = 0; i < views.Length; next += requests[i++].Length) views[i] = new(next, requests[i].Length);
                if (Run(_calls, list, views.Length) == 0) return null;
            }
            var answers = new (string, bool)[views.Length];
            for (var i = 0; i < answers.Length; i++)
            {
                var again = Answer(_calls, i, out var text) != 0;
                answers[i] = (text.ToString(), again);
            }
            return answers;
        }
    }

    /// <summary>
    /// Ends transactions between files that a program has left open. One is ended when a second
    /// call still finds it.
    /// </summary>
    public void FinishOpen()
    {
        lock (_lock)
            if (_calls != 0) FinishOpen(_calls);
    }

    /// <summary>Lets the next program have the actors at once.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_calls == 0) return;
            Free(_calls);
            _calls = 0;
            _store.Dispose();
        }
    }

    [LibraryImport(Library, EntryPoint = Prefix + "new_v1")]
    private static partial nint New(EventSourcedNativeV1.Store store, nint* programs, long count, long mostOpen, byte* error);
    [LibraryImport(Library, EntryPoint = Prefix + "free_v1")]
    private static partial void Free(nint calls);
    [LibraryImport(Library, EntryPoint = Prefix + "run_v1")]
    private static partial int Run(nint calls, EventSourcedNativeV1.Bytes* requests, long count);
    [LibraryImport(Library, EntryPoint = Prefix + "answer_v1")]
    private static partial int Answer(nint calls, long index, out EventSourcedNativeV1.Bytes text);
    [LibraryImport(Library, EntryPoint = Prefix + "finish_open_v1")]
    private static partial long FinishOpen(nint calls);
}
