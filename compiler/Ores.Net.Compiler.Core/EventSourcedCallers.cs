using System.Globalization;
using System.Text;

namespace Ores.Net.Compiler;

using Scalar = EventSourcedScalar;

/// <summary>
/// Event-sourced actors for the rest of a program.
///
/// <para><c>define durable actor X implements EventSourced&lt;...&gt;</c> is compiled by itself.
/// A file that imports it gets a class with the same name instead, which names one actor and
/// makes commands for it (atto-spec architecture/actor-transactions-v1.md). The library file
/// <c>std.distributed.transaction</c> sends them. atto-source.cranelift has the same in
/// src/event_sourced_calls.rs.</para>
/// </summary>
internal static class EventSourcedCallers
{
    /// <summary>The actor in <paramref name="source"/> and what its importers see, or null for any other file.</summary>
    /// <exception cref="FormatException">Why a program cannot use the actor.</exception>
    public static (EventSourcedActor Actor, string Source)? Of(string source)
    {
        if (!source.Contains("EventSourced", StringComparison.Ordinal)) return null;
        string[] words = [.. OresStructuredParser.NominalWords(source)];
        var at = Enumerable.Range(0, words.Length).FirstOrDefault(
            at => words.AsSpan(at) is ["actor", _, "implements", "EventSourced", ..], -1);
        if (at < 0) return null;
        var actor = EventSourcedActor.Parse(source);
        // `define pub durable actor X`, and `pub define` or `define pub enum C`.
        return (actor, Class(actor, words.AsSpan(0, at) is [.., "pub", "durable"], words));
    }

    private static string Class(EventSourcedActor actor, bool isPublic, string[] words)
    {
        static FormatException Refuse(string why) => new("E_EVENT_SOURCED_CALL: " + why);
        var (name, command) = (actor.Name, actor.Types[actor.Command]);
        if (actor.Effect is not null) throw Refuse($"{name} publishes messages, and only a host program can send those so far");
        if (command.IsRecord)
            throw Refuse($"{name} takes the record {command.Name}; a program can send only commands of an enum, int, bool or string");
        string visible = isPublic ? "pub " : "", commands = "", takes, arms;
        if (command.Scalar is { } kind) (takes, arms) = (TypeName(kind), Made("", [("atto_command", kind)]));
        else
        {
            var shown = Enumerable.Range(0, words.Length).Any(at =>
                words.AsSpan(at) is ["define", "pub", "enum", var one, ..] && one == command.Name ||
                words.AsSpan(at) is ["pub", "define", "enum", var two, ..] && two == command.Name);
            if (isPublic && !shown) throw Refuse($"{name} is public, so its commands must be too: define pub enum {command.Name}");
            static string Braces(EventSourcedCase one, Func<(string Name, Scalar Kind), string> show) =>
                one.Fields.Count == 0 ? "" : $" {{ {string.Join(", ", one.Fields.Select(show))} }}";
            var cases = command.Cases.Select(one => one.Name + Braces(one, field => $"{field.Name}: {TypeName(field.Kind)}"));
            commands = $"define {visible}enum {command.Name} {{ {string.Join(", ", cases)} }}\n";
            takes = command.Name;
            arms = "    do match atto_command over\n" + string.Concat(command.Cases.Select((one, index) =>
                $"      on {command.Name}.{one.Name}{Braces(one, field => field.Name)} -> {{ {Made(Item(Number(index + 1)), one.Fields)} }}\n")) + "    end\n";
        }
        return $$"""
            // The callers' side of an event-sourced actor.
            use namespace {{actor.Namespace}};
            import module transaction as atto_transaction from std.distributed.transaction;
            {{commands}}define {{visible}}class {{name}} as
              val String atto_key;
              pub static fnc ref_for(String key): {{name}} { return new {{name}}(key); }
              pub fnc command({{takes}} atto_command): atto_transaction.ActorCommand {
                const atto_to = "{{Item(actor.Namespace)}}{{Item(actor.StoredType)}}" + atto_transaction.item(self.atto_key);
            {{arms}}  }
            end

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    // Names are ASCII, so their length in characters is the one in code points.
    private static string Item(string text) => $"{Number(text.Length)}:{text}";
    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string TypeName(Scalar kind) => kind switch { Scalar.Int => "int", Scalar.Bool => "bool", _ => "String" };

    /// <summary>
    /// Returns the command as text: the actor, the number of the case, and its fields in stored
    /// order, each with its length.
    /// </summary>
    private static string Made(string number, IReadOnlyList<(string Name, Scalar Kind)> fields)
    {
        var text = new StringBuilder($"return new atto_transaction.ActorCommand(atto_to + \"{number}\"");
        foreach (var (name, kind) in fields)
            text.Append(kind == Scalar.Text ? $" + atto_transaction.item({name})" : $" + atto_transaction.item(to_string({name}))");
        return text.Append(");").ToString();
    }
}
