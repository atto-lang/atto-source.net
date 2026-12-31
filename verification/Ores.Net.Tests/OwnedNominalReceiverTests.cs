using Ores.Net.Compiler;

/// <summary>
/// Receivers of class methods: the written forms, the writable receiver worked
/// out from the body, and overloads. Follows atto-spec
/// decisions/2026-12-31-method-receivers-and-field-writes.md.
/// </summary>
internal static class OwnedNominalReceiverTests
{
    private static void Accept(string source) => OresStructuredParser.EmitOwnedNominalCSharp(source);

    private static void Reject(string source, string code)
    {
        try { Accept(source); }
        catch (FormatException e) when (e.Message.StartsWith("NET_NOMINAL_" + code + ":", StringComparison.Ordinal))
        {
            return;
        }
        catch (FormatException e)
        {
            throw new Exception($"Expected {code}, got {e.Message}\n{source}");
        }
        throw new Exception($"Expected {code} rejection\n{source}");
    }

    private static string Counter(string methods) => $$"""
        define class Counter as
          pub let int count = 0;
          {{methods}}
        end
        pub fnc main(): int {
          val mut c = new Counter();
          c.bump(2);
          c.bump(5);
          return c.count;
        }
        """;

    // Outer changes Inner only through its field and through other methods.
    private static string Nested(string field, string look) => $$"""
        define class Inner as
          pub let int n = 0;
          pub add(int by): void { set self.n <- self.n + by; }
          pub read(): int { return self.n; }
        end
        define class Outer as
          pub {{field}} Inner inner;
          pub direct(int by): void { self.inner.add(by); }
          pub indirect(int by): void { self.direct(by); }
          pub alias(int by): void { val mut inner = self.inner; inner.add(by); }
          pub read(): int { return self.inner.read(); }
          pub read_alias(): int { val inner = self.inner; return inner.read(); }
        end
        fnc look(Outer o): int { {{look}} }
        pub fnc main(): int {
          val mut o = new Outer(new Inner());
          o.direct(3);
          o.indirect(4);
          o.alias(5);
          return look(o);
        }
        """;

    internal static void Run()
    {
        WrittenForms();
        NestedWrites();
        Recursion();
        Overloads();
        Interfaces();
        Reject("""
            define class Counter as
              pub let int count;
              pub constructor(mut self)(int n) { self.count = n; }
            end
            pub fnc main(): int { return 0; }
            """, "NAME");
    }

    private static void WrittenForms()
    {
        string canonical = OresStructuredParser.EmitOwnedNominalCSharp(
            Counter("pub bump(int by): void { set self.count <- self.count + by; }"));
        foreach (string method in new[]
        {
            "pub bump(mut self)(int by): void { set self.count <- self.count + by; }",
            "pub bump(mut self, int by): void { set self.count <- self.count + by; }",
            "pub bump(mut this)(int by): void { set this.count <- this.count + by; }",
        })
            if (OresStructuredParser.EmitOwnedNominalCSharp(Counter(method)) != canonical)
                throw new Exception("Receiver form changed the emitted method: " + method);
        Reject(Counter("pub bump(mut this)(int by): void { set self.count <- by; }"), "NAME");
        Reject(Counter("pub bump(mut this)(int this): void { }"), "DUPLICATE");
        Reject(Counter("pub bump(mut this)(int by): void { val this = by; }"), "DUPLICATE");
        Reject(Counter("pub bump(int by): void { set self <- new Counter(); }"), "NAME");
        Reject(Counter("pub bump(self)(int by): void { set self.count <- by; }"), "OWNERSHIP");
        Reject(Counter("pub bump(self, int by): void { set self.count <- by; }"), "OWNERSHIP");
        Reject(Counter("pub bump(this)(int by): void { set this.count <- by; }"), "OWNERSHIP");
        Reject(Counter("""
            pub bump(self)(int by): void { self.put(by); }
            put(int by): void { set self.count <- by; }
            """), "BORROW");
        foreach (string lists in new[]
        {
            "(mut self)(mut self)", "(self)(self)", "(self)(mut self)", "(mut this)(mut self)",
            "(mut self)(mut this)", "(mut self)(mut self)(int by)", "(mut self)(mut self, int by)",
            "(mut self, mut self)", "(mut self, mut self, int by)", "(mut this, int by)",
        })
        {
            bool rejected = false;
            try { Accept($"define class Counter as pub bump{lists}: void {{ }} end pub fnc main(): int {{ return 0; }}"); }
            catch (FormatException) { rejected = true; }
            if (!rejected) throw new Exception("Accepted receiver lists " + lists);
        }
    }

    private static void NestedWrites()
    {
        Accept(Nested("val mut", "return o.read() + o.read_alias();"));
        foreach (string call in new[] { "direct", "indirect", "alias" })
            Reject(Nested("val mut", $"o.{call}(1); return 0;"), "BORROW");
        Reject(Nested("val", "return o.read();"), "BORROW");
    }

    private static void Recursion()
    {
        static string Walk(string look) => $$"""
            define class Walk as
              pub let int seen = 0;
              pub even(int n): int { if n == 0 { return self.seen; } return self.odd(n - 1); }
              pub odd(int n): int { set self.seen <- self.seen + 1; return self.even(n - 1); }
              pub down(int n): int { if n == 0 { return self.seen; } return self.down(n - 1); }
            end
            fnc look(Walk w): int { return {{look}}; }
            pub fnc main(): int { val mut w = new Walk(); val walked = w.even(6); return walked + look(w); }
            """;
        Accept(Walk("w.down(9)"));
        Reject(Walk("w.even(2)"), "BORROW");
    }

    // The receiver's form, name and mut are not part of the overload.
    private static void Overloads()
    {
        string[] none =
        [
            "pub x(): void { set self.count <- 1; }", "pub x(mut self)(): void { set self.count <- 1; }",
            "pub x(mut self): void { set self.count <- 1; }", "pub x(mut this)(): void { set this.count <- 1; }",
        ];
        string[] one =
        [
            "pub x(int n): void { set self.count <- n; }", "pub x(mut self)(int n): void { set self.count <- n; }",
            "pub x(mut self, int n): void { set self.count <- n; }", "pub x(mut this)(int n): void { set this.count <- n; }",
        ];
        static string Pair(string first, string second) => $$"""
            define class Counter as pub let int count = 0; {{first}} {{second}} end
            pub fnc main(): int { val mut c = new Counter(); c.x(); c.x(41); return c.count; }
            """;
        foreach (string first in none)
        {
            foreach (string second in one) Accept(Pair(first, second));
            foreach (string second in none) Reject(Pair(first, second), "OVERLOAD");
        }
        foreach (string first in one)
            foreach (string second in one) Reject(Pair(first, second), "OVERLOAD");
    }

    // A signature has no body, so an interface still says which methods write,
    // and the implementation has to agree.
    private static void Interfaces()
    {
        static string Step(string contract, string body) => $$"""
            define interface Step as step{{contract}}(int by): int; end
            define class Counter implements Step as
              pub let int count = 1;
              pub step(int by): int { {{body}} }
            end
            pub fnc main(): int { val mut c = new Counter(); return c.step(4); }
            """;
        const string write = "set self.count <- self.count + by; return self.count;";
        Accept(Step("(mut self)", write));
        Accept(Step("(mut this)", write));
        Accept(Step("", "return self.count + by;"));
        Reject(Step("", write), "TYPE");
        Reject(Step("(self)", write), "TYPE");
        Reject(Step("(mut self)", "return self.count + by;"), "TYPE");
    }
}
