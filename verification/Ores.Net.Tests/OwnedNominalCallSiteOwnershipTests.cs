using Ores.Net.Compiler;

/// <summary>
/// `mut` and `rebind` parameters: the call says `borrow!` or `take!`, and the
/// body decides whether a loan is enough. Follows atto-spec
/// decisions/2026-12-31-ownership-operators-call-site-only.md.
/// </summary>
internal static class OwnedNominalCallSiteOwnershipTests
{
    private const string Items = """
        define class Item as pub let int x; end
        define class Box as
          val Item item;
          pub constructor(rebind Item item) { self.item = take! item; }
          pub get(): int { return self.item.x; }
        end
        fnc wrap(rebind Item item): Box { return new Box(take! item); }
        fnc wrap_next(mut Item item): Box { set item.x <- item.x + 1; return new Box(take! item); }
        fnc look(rebind Item item): int { return item.x; }
        fnc bump(mut Item item): void { set item.x <- item.x + 1; return; }
        fnc both(rebind mut Item item): int { set item.x <- item.x + 5; return item.x; }
        fnc give(rebind Item item): Item { return take! item; }
        fnc pass(mut Item item): Box { return wrap(take! item); }
        fnc maybe(rebind Item item, bool keep): int {
          if keep do val Box b = new Box(take! item); return b.get(); fi
          return item.x + 1;
        }
        fnc plain(Item item): int { return item.x; }

        """;

    private static string Emit(string source) => OresStructuredParser.EmitOwnedNominalCSharp(source);

    private static string Guest(string body) =>
        Items + "pub fnc main(): int { val mut a = new Item(41); " + body + " }";

    private static void Reject(string source, string code, string text = "")
    {
        try { Emit(source); }
        catch (FormatException e) when (e.Message.StartsWith("NET_NOMINAL_" + code + ":", StringComparison.Ordinal) &&
            e.Message.Contains(text, StringComparison.Ordinal))
        {
            return;
        }
        catch (FormatException e)
        {
            throw new Exception($"Expected {code} {text}, got {e.Message}\n{source}");
        }
        throw new Exception($"Expected {code} rejection\n{source}");
    }

    internal static void Run()
    {
        KeepingNeedsATransfer();
        BorrowingAcceptsBoth();
        MarkersGrantNothingElse();
        EachParameterAlone();
        Interfaces();
        Suspension();
        SameAsTheOldSpelling();
    }

    private static void KeepingNeedsATransfer()
    {
        foreach (string call in new[] { "wrap({0})", "wrap_next({0})", "give({0})", "pass({0})", "maybe({0}, false)" })
        {
            Emit(Guest($"val kept = {string.Format(call, "take! a")}; return 0;"));
            Emit(Guest($"val kept = {string.Format(call, "new Item(3)")}; return a.x;"));
            foreach (string argument in new[] { "a", "borrow! a" })
                Reject(Guest($"val kept = {string.Format(call, argument)}; return 0;"), "OWNERSHIP", "the body keeps parameter item");
            Reject(Guest($"val kept = {string.Format(call, "take! a")}; return a.x;"), "MOVED");
        }
    }

    private static void BorrowingAcceptsBoth()
    {
        Emit(Guest("return look(a) + look(borrow! a) + a.x;"));
        Emit(Guest("bump(borrow! a); return a.x;"));
        Emit(Guest("val n = both(borrow! a); return n + a.x + both(new Item(1));"));
        foreach (string call in new[] { "look", "bump", "both" })
        {
            Emit(Guest($"{call}(take! a); return 7;"));
            // The transfer ends the caller's use, although the body only borrows.
            Reject(Guest($"{call}(take! a); return a.x;"), "MOVED");
        }
        Reject(Guest("bump(a); return a.x;"), "BORROW", "E_BORROW_MUT_REQUIRED");
    }

    private static void MarkersGrantNothingElse()
    {
        Reject(Guest("return plain(take! a);"), "BORROW", "declare it mut or rebind");
        // `rebind` alone gives no right to write, however the value arrives.
        foreach (string argument in new[] { "a", "borrow! a", "take! a" })
            Reject($$"""
                define class Item as pub let int x; end
                fnc write(rebind Item item): void { set item.x <- 1; return; }
                pub fnc main(): int { val mut a = new Item(41); write({{argument}}); return 0; }
                """, "OWNERSHIP");
        Reject("""
            define class Item as pub let int x; end
            fnc give(rebind Item item): Item { return take! item; }
            fnc leak(Item item): Item { return give(take! item); }
            pub fnc main(): int { return 0; }
            """, "OWNERSHIP");
        Reject(Guest("const view = borrow! a; bump(take! a); return view.x;"), "BORROW");
        foreach (string written in new[] { "rebind take! Item item", "rebind borrow! Item item" })
            Reject($$"""
                define class Item as pub let int x; end
                fnc f({{written}}): int { return item.x; }
                pub fnc main(): int { return 0; }
                """, "SIGNATURE");
        const string count = "fnc count(rebind int n): int { set n <- n + 1; return n; } pub fnc main(): int { return count(4); }";
        Emit(count);
        Reject(count.Replace("rebind int", "int"), "OWNERSHIP");
        // `rebind` stays usable as a name.
        Emit("fnc same(int rebind): int { return rebind; } pub fnc main(): int { return same(6); }");
    }

    private static void EachParameterAlone()
    {
        static string Merge(string arguments, string after = "") => Items + $$"""
            fnc merge(mut Item kept, mut Item used, rebind Item seen): Box {
              set used.x <- used.x + seen.x;
              set kept.x <- kept.x + used.x;
              return new Box(take! kept);
            }
            pub fnc main(): int {
              val mut a = new Item(1); val mut b = new Item(10); val mut c = new Item(100);
              val made = merge({{arguments}});
              return made.get(){{after}};
            }
            """;
        Emit(Merge("take! a, borrow! b, c", " + b.x + c.x"));
        Emit(Merge("take! a, take! b, take! c"));
        Emit(Merge("used: borrow! b, seen: c, kept: take! a", " + b.x"));
        Reject(Merge("borrow! a, borrow! b, c"), "OWNERSHIP", "keeps parameter kept");
        Reject(Merge("take! a, take! b, c", " + b.x"), "MOVED");
        Reject(Merge("take! a, borrow! b, b"), "BORROW");
    }

    private static void Interfaces()
    {
        static string Sink(string declared, string body, string argument) => Items + $$"""
            define interface Sink as accept({{declared}} item): int; end
            define class Taker implements Sink as
              pub accept({{declared}} item): int { {{body}} }
            end
            fnc send(Sink sink, mut Item item): int { return sink.accept({{argument}}); }
            pub fnc main(): int { val sink = new Taker(); return send(sink, new Item(7)); }
            """;
        const string keeps = "val Box b = new Box(take! item); return b.get();";
        const string reads = "return item.x + 1;";
        // Nothing shows whether an implementation keeps a `rebind` parameter.
        Emit(Sink("rebind Item", keeps, "take! item"));
        Emit(Sink("rebind Item", reads, "take! item"));
        Reject(Sink("rebind Item", reads, "item"), "OWNERSHIP", "through an interface, rebind parameter item always receives the value");
        // `mut` can be lent, so no implementation may keep it.
        Emit(Sink("mut Item", reads, "borrow! item"));
        Emit(Sink("mut Item", reads, "take! item"));
        Reject(Sink("mut Item", keeps, "take! item"), "TYPE");
        // Bodies are read once before the check that every class has every method.
        Reject("""
            define class Item as pub let int x; end
            define interface Sink as accept(mut Item item): int; end
            define class Empty implements Sink as pub let int n; end
            fnc send(mut Sink sink, mut Item item): int { return sink.accept(take! item); }
            pub fnc main(): int { return 0; }
            """, "TYPE", "accept");
    }

    private static void Suspension()
    {
        static string Later(string parameter, string argument) => $$"""
            define class Item as pub let int x; end
            susp fnc later({{parameter}} item): int { await process.sleep_async(1); return item.x; }
            pub susp fnc main(): int { val mut a = new Item(41); val n = await later({{argument}}); return n; }
            """;
        foreach (string parameter in new[] { "rebind Item", "mut Item", "rebind mut Item" })
            Emit(Later(parameter, "take! a"));
        foreach (string parameter in new[] { "mut Item", "rebind mut Item" })
            Reject(Later(parameter, "borrow! a"), "OWNERSHIP", "a loan to mut parameter item cannot cross a suspension");
        Emit(Later("rebind Item", "a"));
    }

    // The parameter's spelling changes what the checker allows, not the code.
    private static void SameAsTheOldSpelling()
    {
        static string Give(string parameter) => $$"""
            define class Item as pub let int x; end
            fnc give({{parameter}} item): Item { return take! item; }
            fnc read({{parameter}} item): int { return item.x; }
            pub fnc main(): int { val a = new Item(5); val b = give(take! a); return read(take! b); }
            """;
        string old = Emit(Give("take! Item"));
        foreach (string parameter in new[] { "rebind Item", "mut Item", "rebind mut Item" })
            if (Emit(Give(parameter)) != old) throw new Exception("Parameter spelling changed the emitted code: " + parameter);
    }
}
