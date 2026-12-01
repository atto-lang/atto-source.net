using System.Globalization;
using Ores.Net.Runtime;

namespace Ores.Net.Compiler;

internal readonly record struct TaskI64FrameStep(int Kind, ulong Operand = 0,
    Expression? Value = null, int Slot = 0, IteratorReturn? Return = null);

public sealed class VerifiedChannelTaskI64Program
{
    internal int Capacity { get; }
    internal IReadOnlyList<TaskI64FrameStep> Receiver { get; }
    internal IReadOnlyList<TaskI64FrameStep> Sender { get; }

    internal VerifiedChannelTaskI64Program(int capacity, List<TaskI64FrameStep> receiver, List<TaskI64FrameStep> sender)
    {
        Capacity = capacity;
        Receiver = Array.AsReadOnly(receiver.ToArray());
        Sender = Array.AsReadOnly(sender.ToArray());
    }
}

/// <summary>Checks one bounded scalar channel and two statically owned continuations.</summary>
public static class ChannelTaskI64Source
{
    public static VerifiedChannelTaskI64Program Check(string source)
    {
        var tokens = TaskI64Source.Tokenize(source);
        int at = 0;
        string Current() => at < tokens.Count ? tokens[at] : "";
        FormatException Error(string message) => new($"Channel Task-i64 token {at}: {message}");
        bool Take(string token)
        {
            if (Current() != token) return false;
            at++;
            return true;
        }
        void Expect(string token)
        {
            if (!Take(token)) throw Error($"expected '{token}'");
        }
        string Binding()
        {
            string name = Current();
            if (!TaskI64Source.IsBinding(name) || name is "Channel" or "readch" or "writech")
                throw Error("expected an ordinary binding name");
            at++;
            return name;
        }
        Expression Scalar(Dictionary<string, int> slots)
        {
            int start = at;
            while (Current() != ";" && Current().Length != 0)
            {
                string token = Current();
                if (!slots.ContainsKey(token) &&
                    !(token is "(" or ")" or "+" or "-" or "*" ||
                        char.IsAsciiDigit(token[0]) && token.All(c => char.IsAsciiDigit(c) || c == '_')))
                    throw Error("scalar expressions require checked int literals and initialized local bindings");
                if (++at - start > 256) throw Error("scalar expression budget exceeded");
            }

            var expression = OresParser.ParseFrameScalar(
                string.Join(' ', tokens.GetRange(start, at - start)), slots);
            Expect(";");
            return expression;
        }
        void Append(List<TaskI64FrameStep> frame,
            TaskI64FrameStep step)
        {
            if (frame.Count >= RootTaskI64.MaxSuspensionSteps +
                (step.Kind == RootTaskI64.StepComplete ? 1 : 0))
                throw Error("continuation step budget exceeded");
            frame.Add(step);
        }

        Take("pub");
        if (!Take("susp")) Expect("suspends");
        Expect("fnc"); Expect("main"); Expect("("); Expect(")"); Expect(":"); Expect("int");
        Expect("{"); Expect("val"); Expect("Channel"); Expect("<"); Expect("int"); Expect(">");
        string channel = Binding();
        Expect("="); Expect("Channel"); Expect("."); Expect("new"); Expect("<"); Expect("int");
        Expect(">"); Expect("(");
        if (!int.TryParse(Current(), NumberStyles.None, CultureInfo.InvariantCulture, out int capacity) ||
            capacity is < 0 or > RootTaskI64.MaxChannelCapacity)
            throw Error($"channel capacity must be in 0..{RootTaskI64.MaxChannelCapacity}");
        at++;
        Expect(")"); Expect(";"); Expect("val"); Expect("TaskFuture");
        Expect("<"); Expect("int"); Expect(">");
        string producerName = Binding();
        if (producerName == channel) throw Error("task and channel need distinct bindings");
        Expect("="); Expect("task"); Expect("<"); Expect("int"); Expect(">"); Expect("{");

        int reads = 0, writes = 0;
        List<TaskI64FrameStep> Frame(bool child)
        {
            var frame = new List<TaskI64FrameStep>();
            var locals = new Dictionary<string, int>(StringComparer.Ordinal);
            var futures = new Dictionary<string, (int Id, bool Read)>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal) { channel, producerName };
            int receipts = 0;
            bool joined = false;

            void Bind(string name)
            {
                if (!names.Add(name)) throw Error("duplicate channel-frame binding");
            }
            ulong Store(string name)
            {
                Bind(name);
                int slot = locals.Count + 1;
                locals.Add(name, slot);
                return (ulong)slot;
            }
            (int Id, bool Read) Consume(string name, bool read)
            {
                if (!futures.Remove(name, out var future) || future.Read != read)
                    throw Error("E_CHANNEL_RECEIPT: expected an unconsumed Future of the required payload");
                return future;
            }

            while (Current() is not ("return" or "^"))
            {
                if (Take("await"))
                {
                    if (Take("sleep"))
                    {
                        if (names.Contains("sleep")) throw Error("timer intrinsic is shadowed");
                        Expect("(");
                        ulong nanoseconds = TaskI64Source.ParseDuration(Current());
                        at++;
                        Expect(")"); Expect(";");
                        Append(frame, new(RootTaskI64.StepSleep, nanoseconds));
                    }
                    else
                    {
                        var receipt = Consume(Binding(), read: false);
                        Expect(";");
                        Append(frame, new(RootTaskI64.StepAwaitChannelWrite, (ulong)receipt.Id));
                    }
                    continue;
                }
                if (Take("rt"))
                {
                    Expect("cooperate"); Expect(";");
                    Append(frame, new(RootTaskI64.StepCooperate));
                    continue;
                }
                if (Take("val"))
                {
                    if (Take("Future"))
                    {
                        Expect("<");
                        bool read = Take("int");
                        if (!read) Expect("void");
                        Expect(">");
                        string futureName = Binding();
                        Bind(futureName);
                        int receipt = ++receipts;
                        futures.Add(futureName, (receipt, read));
                        Expect("="); Expect("nb");
                        if (read)
                        {
                            Expect("readch"); Expect(channel); Expect(";");
                            Append(frame, new(RootTaskI64.StepBeginChannelRead, (ulong)receipt));
                            reads++;
                        }
                        else
                        {
                            Expect("writech"); Expect(channel); Expect(",");
                            Append(frame, new(RootTaskI64.StepBeginChannelWrite, (ulong)receipt,
                                Value: Scalar(locals)));
                            writes++;
                        }
                        continue;
                    }

                    Expect("int");
                    string local = Binding();
                    Expect("=");
                    if (Take("await"))
                    {
                        string target = Binding();
                        Expect(";");
                        ulong slot = Store(local);
                        if (!child && target == producerName && !joined)
                        {
                            Append(frame, new(RootTaskI64.StepJoinChannelProducer, slot));
                            joined = true;
                        }
                        else
                        {
                            var receipt = Consume(target, read: true);
                            Append(frame, new(RootTaskI64.StepAwaitChannelRead,
                                (slot << 32) | (uint)receipt.Id));
                        }
                    }
                    else
                    {
                        Expect("readch"); Expect(channel); Expect(";");
                        Append(frame, new(RootTaskI64.StepReadChannel, Store(local)));
                        reads++;
                    }
                    continue;
                }
                if (Take("writech"))
                {
                    Expect(channel); Expect(",");
                    Append(frame, new(RootTaskI64.StepWriteChannel, Value: Scalar(locals)));
                    writes++;
                }
                else
                {
                    Expect(channel);
                    if (Take(">>"))
                    {
                        Expect("val"); Take("int");
                        string local = Binding();
                        Expect(";");
                        Append(frame, new(RootTaskI64.StepReadChannel, Store(local)));
                        reads++;
                    }
                    else
                    {
                        Expect("<<");
                        Append(frame, new(RootTaskI64.StepWriteChannel, Value: Scalar(locals)));
                        writes++;
                    }
                }
            }

            if (futures.Count != 0)
                throw Error("E_CHANNEL_RECEIPT: all submitted channel Futures must be awaited before return");
            if (!child && !joined) throw Error("the root must join the channel child");
            at++;
            Append(frame, new(RootTaskI64.StepComplete, Value: Scalar(locals)));
            Expect("}");
            return frame;
        }

        var sender = Frame(child: true);
        Expect(";");
        var receiver = Frame(child: false);
        if (writes == 0 || writes != reads)
            throw Error("the closed channel requires one matched read for each write");
        if (at != tokens.Count) throw Error("trailing source");
        return new VerifiedChannelTaskI64Program(capacity, receiver, sender);
    }
}
