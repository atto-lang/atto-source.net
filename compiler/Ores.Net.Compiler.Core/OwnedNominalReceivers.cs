namespace Ores.Net.Compiler;

public static partial class OresStructuredParser
{
    private sealed partial class NominalSourceReader
    {
        /// <summary>What one method body does with an unwritten receiver.</summary>
        private sealed class ReceiverTrial
        {
            internal bool Writes { get; set; }

            // Methods called on the receiver, or on an object it holds, whose
            // own receiver is unwritten as well.
            internal HashSet<Method> Calls { get; } = [];
        }

        // Methods whose unwritten receiver has to be writable.
        private readonly HashSet<(string Owner, string Name, int Arity)> writingReceivers = [];

        // Present only in the reader that InferWritingReceivers discards.
        private ReceiverTrial? receiverTrial;

        private bool WritableReceiver => method!.MutableReceiver || receiverTrial is not null && method.ImplicitReceiver;

        private bool FromReceiver(Value value)
        {
            Binding? root = value.Binding;
            while (root?.Loan is { } loan) root = loan.Root;
            return root is not null && root == selfBinding;
        }

        private void NoteWrite(Value value)
        {
            if (receiverTrial is not null && FromReceiver(value)) receiverTrial.Writes = true;
        }

        // Formals written `mut` or `rebind` whose body keeps the value, by unit
        // and name token.
        private readonly HashSet<(string Unit, int At)> keptParameters = [];

        private void InferFromBodies(bool allowLibrary)
        {
            InferKeptParameters(allowLibrary);
            InferWritingReceivers(allowLibrary);
        }

        private NominalSourceReader? Trial(bool allowLibrary)
        {
            var trial = new NominalSourceReader(sourceScopes.Select(scope => scope.Unit).ToArray())
            {
                receiverTrial = new ReceiverTrial()
            };
            trial.keptParameters.UnionWith(keptParameters);
            try { trial.Prepare(allowLibrary); }
            catch (FormatException) { return null; }
            return trial;
        }

        // A formal keeps its value when the body checks with the value owned
        // but not with the value lent. A body that fails both ways keeps the
        // loan as written, and the ordinary pass reports the error. The answer
        // never depends on another callable: passing `take!` on needs an owned
        // value however the callee uses it.
        private void InferKeptParameters(bool allowLibrary)
        {
            if (!sourceScopes.Any(scope => scope.Tokens.Any(token => token.Text is "mut" or "rebind")) ||
                Trial(allowLibrary) is not { } trial) return;
            foreach (Method declaration in trial.classes.Values.Where(owner => !owner.Interface)
                .SelectMany(owner => owner.Methods.Values.SelectMany(overloads => overloads).Concat(owner.Constructors))
                .Concat(trial.functions.Values).Where(declaration => !declaration.SignatureOnly))
            {
                int[] open = Enumerable.Range(0, declaration.Parameters.Count).Where(i =>
                    declaration.Parameters[i] is { Transfer: true, Mode: not ParameterMode.Take }).ToArray();
                if (open.Length == 0 || trial.Checks(declaration, []) || !trial.Checks(declaration, open)) continue;
                foreach (int lent in open)
                    if (open.Length == 1 || !trial.Checks(declaration, open.Where(i => i != lent)))
                        keptParameters.Add((declaration.Unit, declaration.Parameters[lent].At));
            }
        }

        private bool Checks(Method declaration, IEnumerable<int> owned)
        {
            var parameters = declaration.Parameters.ToArray();
            foreach (int i in owned) parameters[i] = parameters[i] with { Mode = ParameterMode.Take };
            Method read = declaration with { Parameters = parameters };
            if (parksForOutput.Contains(declaration)) parksForOutput.Add(read);
            receiverTrial = new ReceiverTrial();
            output.Clear();
            try { EmitMethod(read); }
            catch (FormatException) { return false; }
            return true;
        }

        // Read each body once in a separate reader as if its receiver were
        // writable. Writes then travel from a method to its callers, so
        // recursion needs no special case. A source error ends that body's
        // trial; the ordinary pass, which runs with the final receivers,
        // reports it.
        private void InferWritingReceivers(bool allowLibrary)
        {
            if (Trial(allowLibrary) is not { } trial) return;
            var callers = new Dictionary<(string, string, int), List<Method>>();
            var writers = new Stack<Method>();
            foreach (Method declaration in trial.classes.Values.SelectMany(owner => owner.Methods.Values)
                .SelectMany(overloads => overloads).Where(declaration => declaration.ImplicitReceiver))
            {
                trial.receiverTrial = new ReceiverTrial();
                trial.output.Clear();
                try { trial.EmitMethod(declaration); }
                catch (FormatException) { }
                if (trial.receiverTrial.Writes) writers.Push(declaration);
                foreach (Method callee in trial.receiverTrial.Calls)
                {
                    if (!callers.TryGetValue(ReceiverKey(callee), out List<Method>? known))
                        callers.Add(ReceiverKey(callee), known = []);
                    known.Add(declaration);
                }
            }
            while (writers.TryPop(out Method? writer))
                if (writingReceivers.Add(ReceiverKey(writer)) &&
                    callers.TryGetValue(ReceiverKey(writer), out List<Method>? reached))
                    foreach (Method caller in reached) writers.Push(caller);
        }

        private static (string, string, int) ReceiverKey(Method declaration) =>
            (declaration.Owner!, declaration.Name, declaration.Parameters.Count);
    }
}
