using System.Globalization;
using System.Text;

namespace Ores.Net.Compiler;

// Objects in the state of a general actor. The state keeps the values of the
// fields as text in the actor's own memory. A loan works on an object made from
// it, and the values go back when the loan ends.
public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        // The name of a class, maybe one that the reader has not come to yet.
        private static bool ClassName(NominalType type) => type is { Argument: null, Error: null, Owned: true, OwningEnum: false, EnumCase: false };

        private bool StateObject(NominalType type) => StateObject(type, []);
        private bool StateObject(NominalType type, HashSet<string> around)
        {
            if (!ClassName(type) || !classes.TryGetValue(type.Name, out Class? owner) || owner.Interface || owner.ActorState ||
                owner.NativeState || owner.StoredState || owner.RowOf is not null || owner.Fields.Count == 0 || !around.Add(type.Name)) return false;
            bool kept = owner.Fields.All(field => !field.Type.Targets && (MailStateType(field.Type) || StateObject(field.Type, around)));
            around.Remove(type.Name);
            return kept;
        }

        private void RequireStateObjects(IEnumerable<Field> fields)
        {
            foreach (Field field in fields.Where(field => ClassName(field.Type)))
            {
                if (!StateObject(field.Type)) throw Error("STATE", StateTypes + ": " + field.Name);
                ValidateType(field.Type);
            }
        }

        // Whether a value of this type names a running actor.
        private bool HoldsActor(NominalType type) => HoldsActor(type, new HashSet<string>(StringComparer.Ordinal));
        private bool HoldsActor(NominalType type, HashSet<string> seen) => type.ActorReference || type.Targets ||
            type.Option && HoldsActor(type.Argument!, seen) ||
            type.Enum && seen.Add(type.Name) && EnumOf(type).Variants.Any(variant => variant.Fields.Any(field => HoldsActor(field.Type, seen))) ||
            ClassName(type) && seen.Add(type.Name) && classes.TryGetValue(type.Name, out Class? owner) && owner.Fields.Any(field => HoldsActor(field.Type, seen));

        // `let Point at = new Point(1, 2);` becomes a function without parameters
        // that returns the object, so the value is checked like any other code.
        private string StateObjectDefault(int type, int typeEnd)
        {
            int start = index;
            for (int nested = 0; nested != 0 || Current.Text != ";"; index++)
            {
                if (Current.Text.Length == 0) throw Error("SYNTAX", "unterminated state field");
                nested += Current.Text is "(" or "{" or "[" ? 1 : Current.Text is ")" or "}" or "]" ? -1 : 0;
            }
            int end = index;
            Token At(string text) => tokens[start] with { Text = text };
            Token[] body = [At("("), At(")"), At(":"), .. tokens.GetRange(type, typeEnd - type), At("{"), At("return"),
                .. tokens.GetRange(start, end - start), At(";"), At("}"), tokens[^1]];
            index = tokens.Count;
            tokens.AddRange(body);
            Method made = ReadMethod(null, false, named: "atto_state_value_" + functions.Count.ToString(CultureInfo.InvariantCulture));
            if (!functions.TryAdd(currentScope.Canonical(made.Name), made)) throw Error("DUPLICATE", "function " + made.Name);
            index = end;
            return "NominalProgram." + CallableCode(made) + "()";
        }

        private void EmitStateObject(Field field, int at)
        {
            string type = TypeCode(field.Type), held = "held_" + at.ToString(CultureInfo.InvariantCulture);
            Line(1, $"private {type}? {held};");
            Line(1, $"internal {type} {FieldIdentifier(field.Name)} {{ get => {held} ??= {type}.Decode(ReadText({at})); set {{ {held} = null; WriteText({at}, value.Encode()); }} }}");
        }

        /// <summary>The end of a loan, also of one that an error leaves.</summary>
        private void EmitStateObjectsClose(Class state)
        {
            (Field Field, int At)[] objects = [.. state.Fields.Select((field, at) => (field, at)).Where(item => ClassName(item.field.Type))];
            if (objects.Length == 0) return;
            Line(1, "protected override void CloseObjects(bool write)");
            Line(1, "{");
            foreach (var (field, at) in objects)
                Line(2, $"if (held_{at} is {{ }} object_{at}) {{ held_{at} = null; {(field.Rebind ? $"if (write) WriteText({at}, object_{at}.Encode()); " : "")}}}");
            Line(1, "}");
        }

        // `copy!` is shallow, so an object with another one inside needs `copy!!`.
        private Value? CopiedStateObject(Value place, bool deep)
        {
            if (!inStateGuard || place.Mode != Access.Borrow || !StateObject(place.Type) || place.Binding is not { } root ||
                !classes.TryGetValue(root.Type.Name, out Class? state) || !state.NativeState ||
                !deep && classes[place.Type.Name].Fields.Any(field => ClassName(field.Type))) return null;
            EnsureReadable(place);
            return new Value(place.Type, Access.Owned, $"{TypeCode(place.Type)}.Decode({place.Code}.Encode())", Writable: true);
        }
    }
}
