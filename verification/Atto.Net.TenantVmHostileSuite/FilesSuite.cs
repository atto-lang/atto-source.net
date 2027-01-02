// Tenants that read and write files, run from .NET. The guests are copier.atto and copier_waits.atto of
// tests/tenant-vm/lowered/typed in atto-source.llvm: they copy a file, and where they cannot read it, they write the reason
// instead. The first sends messages to the file service, and the second waits with `await`. What the service itself refuses
// is tested there.
using System.Text.Json;
using Atto.Net.Tenancy;

internal sealed class FilesSuite : IDisposable
{
    private const int Files = 0, Copier = 1;
    private readonly TenantVMHost _host;
    private readonly TenantFiles _files;
    private readonly TenantGuest _guest;
    private readonly ActorTypes _types;
    private readonly string _folder;
    // Whether the guest is the one that waits. It has the service after its own actors, and no arguments.
    private readonly bool _waits;

    private int ServiceKind => _waits ? Copier : Files;
    private int CopierKind => _waits ? Files : Copier;

    public static int Run(string corePath, string guests)
    {
        foreach (bool waits in new[] { false, true })
        {
            using var suite = new FilesSuite(corePath, Path.Combine(guests, waits ? "atto_typed_copier_waits" : "atto_typed_copier"), waits);
            suite.Permissions();
            if (!waits) suite.Refusals();
            suite.ManyAtOnce();
            Directory.Delete(suite._folder, recursive: true);
        }
        Console.WriteLine("FILES_SUITE_PASS");
        return 0;
    }

    private FilesSuite(string corePath, string guest, bool waits)
    {
        _waits = waits;
        _host = new TenantVMHost(corePath, 4, 100);
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(guest, "manifest.json")));
        string library = manifest.RootElement.GetProperty("library").GetString()!, digest = manifest.RootElement.GetProperty("sha256").GetString()!;
        _guest = _host.LoadGuest(Path.Combine(guest, library), digest, GuestTrust.Reviewed);
        _types = _host.ReadActorTypes(File.ReadAllText(Path.Combine(guest, "actors.json")), digest);
        _files = new TenantFiles(_host, 2);
        // Not in the temporary folder, whose path holds a link on macOS.
        _folder = Path.Combine(Environment.CurrentDirectory, "files-suite-" + Environment.ProcessId);
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        _files.Dispose();
        _types.Dispose();
        _guest.Dispose();
        _host.Dispose();
    }

    private sealed record Tenant(FilesSuite Suite, TenantVM Vm, TenantActor Files, TenantActor Copier) : IDisposable
    {
        // What the copy holds afterwards, or - if there is none.
        public string Copy(string root, string from)
        {
            string to = Path.Combine(root, "out", "copy.txt");
            File.Delete(to);
            byte[] message = Suite._types.Message(Suite.CopierKind, $$"""{"source": "{{from}}", "to": "out/copy.txt"}""");
            Same(Copier.Call(message, [], out _), TenantVMStatus.Ok);
            Same(Vm.WaitIdle(TimeSpan.FromSeconds(10)), true);
            return File.Exists(to) ? File.ReadAllText(to) : "-";
        }
        public void Dispose()
        {
            Files.Dispose();
            Copier.Dispose();
            Vm.Dispose();
        }
    }

    private static void Same<T>(T got, T want, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(got, want)) throw new InvalidOperationException($"{what} got {got}, want {want}");
    }

    // A new folder with in/a.txt, which holds its name, and an empty folder out.
    private string Root(string name)
    {
        string root = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.Combine(root, "in"));
        Directory.CreateDirectory(Path.Combine(root, "out"));
        File.WriteAllText(Path.Combine(root, "in", "a.txt"), name);
        return root;
    }

    private Tenant Open(string name, FileGrant grant)
    {
        TenantVM vm = _host.Open(name, _guest, TimeSpan.FromSeconds(5));
        TenantActor files = _files.Open(vm, ServiceKind, _types, grant), copier = vm.Spawn(CopierKind);
        if (!_waits) Same(copier.Call(_types.Arguments(Copier, """[{"ActorRef": 0}]""", [files]), [], out _), TenantVMStatus.Ok);
        return new Tenant(this, vm, files, copier);
    }

    private static FileScopes Scopes(string read, string write) => new() { AllowRead = read, AllowWrite = write };

    // That each permission lands in the field with its name.
    private void Permissions()
    {
        string root = Root("one");
        var all = new FileGrant(root, Scopes("*", "*"));
        using (Tenant tenant = Open("all", all))
        {
            Same(tenant.Copy(root, "in/a.txt"), "one");
            Same(tenant.Copy(root, "in/none.txt"), "not_found");
            Same(tenant.Copy(root, "../one/in/a.txt"), "invalid_path");
            Same(tenant.Files.Stop(), TenantVMStatus.Ok);
            Same(tenant.Copy(root, "in/a.txt"), "-");
        }
        using (Tenant none = Open("none", new FileGrant(root, new FileScopes()))) Same(none.Copy(root, "in/a.txt"), "-");
        using (Tenant few = Open("few", all with { MaxWrittenBytes = 2 })) Same(few.Copy(root, "in/a.txt"), "-");

        Func<FileScopes, FileGrant>[] ceilings =
        [
            s => all with { Host = s }, s => all with { Artifact = s }, s => all with { Launch = s },
            s => all with { Tenant = s }, s => all with { Actor = s }, s => all with { Delegation = s }
        ];
        (FileScopes Scopes, string Want)[] less =
        [
            (Scopes("in", "out"), "one"),
            (Scopes("out", "*"), "permission_denied"),
            (Scopes("*", "in"), "-"),
            (Scopes("*", "*") with { DenyRead = "in" }, "permission_denied"),
            (Scopes("*", "*") with { DenyWrite = "out" }, "-")
        ];
        for (int i = 0; i < less.Length; ++i)
        {
            for (int ceiling = 0; ceiling < ceilings.Length; ++ceiling)
            {
                using Tenant tenant = Open($"less.{i}.{ceiling}", ceilings[ceiling](less[i].Scopes));
                Same(tenant.Copy(root, "in/a.txt"), less[i].Want, $"ceiling {ceiling} with {less[i].Scopes}");
            }
        }
    }

    private static string Refused(Action open)
    {
        try { open(); }
        catch (ValueRefusedException error) { return error.Message; }
        throw new InvalidOperationException("it was allowed");
    }

    private void Refusals()
    {
        string root = Root("refusals");
        using TenantVM vm = _host.Open("refusals", _guest, TimeSpan.FromSeconds(5));
        string Why(int kind, string at, FileScopes scopes) => Refused(() => _files.Open(vm, kind, _types, new FileGrant(at, scopes)));
        FileScopes all = Scopes("*", "*");
        Same(Why(Files, root, Scopes("in\0", "*")), "a text holds a NUL");
        Same(Why(Files, root, Scopes("..", "*")).EndsWith("is not valid: Invalid argument", StringComparison.Ordinal), true);
        Same(Why(Files, Path.Combine(root, "none"), all).Contains("No such file", StringComparison.Ordinal), true);
        Same(Why(Copier, root, all), "Copier does not receive ReadText");
        const string Arguments = """[{"ActorRef": 0}]""";
        Same(Refused(() => _types.Arguments(Copier, Arguments, [])), "init[0]: there is no target 0");
        using TenantActor copier = vm.Spawn(Copier);
        Same(Refused(() => _types.Arguments(Copier, Arguments, [copier])).Contains("target 0 is a Copier", StringComparison.Ordinal), true);
        vm.Kill();
        vm.WaitClosed();
        Same(vm.WaitIdle(TimeSpan.Zero), true);
        try
        {
            _files.Open(vm, Files, _types, new FileGrant(root, all));
            throw new InvalidOperationException("a tenant that has ended got files");
        }
        catch (TenantVMException) { }
    }

    private void ManyAtOnce()
    {
        Exception? failure = null;
        Thread[] threads = [.. Enumerable.Range(0, 20).Select(number => new Thread(() =>
        {
            try
            {
                string name = "many." + number, root = Root(name);
                using Tenant tenant = Open(name, new FileGrant(root, Scopes("in", "out")));
                for (int i = 0; i < 20; ++i) Same(tenant.Copy(root, "in/a.txt"), name);
            }
            catch (Exception error) { failure = error; }
        }))];
        foreach (Thread thread in threads) thread.Start();
        foreach (Thread thread in threads) thread.Join();
        if (failure is not null) throw new InvalidOperationException("one of many tenants", failure);
    }
}
