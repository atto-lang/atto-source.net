using System.Globalization;
using System.Text;

namespace Ores.Net.Compiler;

using Scalar = EventSourcedScalar;

/// <summary>
/// Event-sourced actors for the rest of a program.
///
/// <para><c>define durable actor X implements EventSourced&lt;...&gt;</c> is compiled by itself.
/// A file that imports it gets a class with the same name instead, which names one actor, and
/// makes commands for it and questions for its state (atto-spec
/// architecture/actor-transactions-v1.md). The library file <c>std.distributed.transaction</c>
/// sends them. atto-source.cranelift has the same in src/event_sourced_calls.rs.</para>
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
            if (isPublic && !Shown(words, "enum", command.Name)) throw Refuse($"{name} is public, so its commands must be too: define pub enum {command.Name}");
            commands = Enum(visible, command);
            takes = command.Name;
            arms = "    do match atto_command over\n" + string.Concat(command.Cases.Select((one, index) =>
                $"      on {command.Name}.{one.Name}{Braces(one, field => field.Name)} -> {{ {Made(Item(Number(index + 1)), one.Fields)} }}\n")) + "    end\n";
        }
        string to = Item(actor.Namespace) + Item(actor.StoredType);
        var (type, state) = State(actor, isPublic, words, to);
        return $$"""
            // The callers' side of an event-sourced actor.
            use namespace {{actor.Namespace}};
            import module transaction as atto_transaction from std.distributed.transaction;
            {{commands}}{{type}}define {{visible}}class {{name}} as
              val String atto_key;
              pub static fnc ref_for(String key): {{name}} { return new {{name}}(key); }
              pub fnc command({{takes}} atto_command): atto_transaction.ActorCommand {
                const atto_to = "{{to}}" + atto_transaction.item(self.atto_key);
            {{arms}}  }
            {{state}}end

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// The type of the state for the importers, and the method that asks for it. Both are empty
    /// if the actor is public and its state is not.
    /// </summary>
    private static (string Type, string Method) State(EventSourcedActor actor, bool isPublic, string[] words, string to)
    {
        var state = actor.Types[actor.State];
        string visible = isPublic ? "pub " : "", name = state.Name, type = "", made;
        if (state.Scalar is { } kind) (name, made) = (TypeName(kind), $"  return {Read("atto_text", kind)};\n");
        else
        {
            if (isPublic && !Shown(words, state.IsRecord ? "record" : "enum", name)) return ("", "");
            made = "  const atto_parts = atto_transaction.items(atto_text);\n";
            if (state.IsRecord)
            {
                // A class, because programs have no records. Nobody can change its fields.
                var fields = state.Cases[0].Fields;
                type = $"define {visible}class {name} as\n{string.Concat(fields.Select(field => $"  pub val {TypeName(field.Kind)} {field.Name};\n"))}end\n";
                made += $"  return new {name}({string.Join(", ", fields.Select((field, at) => Read($"atto_parts.get({Number(at)})", field.Kind)))});\n";
            }
            else
            {
                type = Enum(visible, state);
                for (var number = 1; number <= state.Cases.Count; number++)
                {
                    var (one, at) = (state.Cases[number - 1], 0);
                    var value = $"{name}.{one.Name}{Braces(one, field => $"{field.Name}: {Read($"atto_parts.get({Number(++at)})", field.Kind)}")}";
                    // The runtime gives no other number.
                    made += number == state.Cases.Count ? $"  return {value};\n"
                        : $"  if atto_parts.get(0) == \"{Number(number)}\" do return {value}; fi\n";
                }
            }
        }
        return ($"{type}fnc atto_state(String atto_text): {name} {{\n{made}}}\n", $$"""
              pub fnc state(): atto_transaction.ActorState<{{name}}> {
                return new atto_transaction.ActorState<{{name}}>("{{to}}" + atto_transaction.item(self.atto_key), atto_state);
              }

            """);
    }

    private static string Read(string text, Scalar kind) => kind switch
    {
        Scalar.Int => $"atto_transaction.number({text})",
        Scalar.Bool => $"{text} == \"true\"",
        _ => text,
    };

    /// <summary>True if the file has <c>define pub KIND NAME</c> or <c>pub define KIND NAME</c>.</summary>
    private static bool Shown(string[] words, string kind, string name) => Enumerable.Range(0, words.Length).Any(at =>
        words.AsSpan(at) is ["define", "pub", var one, var first, ..] && (one, first) == (kind, name) ||
        words.AsSpan(at) is ["pub", "define", var two, var second, ..] && (two, second) == (kind, name));

    private static string Enum(string visible, EventSourcedType type) =>
        $"define {visible}enum {type.Name} {{ {string.Join(", ", type.Cases.Select(one => one.Name + Braces(one, field => $"{field.Name}: {TypeName(field.Kind)}")))} }}\n";

    private static string Braces(EventSourcedCase one, Func<(string Name, Scalar Kind), string> show) =>
        one.Fields.Count == 0 ? "" : $" {{ {string.Join(", ", one.Fields.Select(show))} }}";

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
