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
        static Dictionary<string, int> NewSlots() => new(StringComparer.Ordinal);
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

        var sender = new List<TaskI64FrameStep>();
        var senderSlots = NewSlots();
        int writes = 0;
        while (Current() is not ("return" or "^"))
        {
            if (Take("await"))
            {
                if (channel == "sleep") throw Error("timer intrinsic is shadowed");
                Expect("sleep"); Expect("(");
                ulong nanoseconds = TaskI64Source.ParseDuration(Current());
                at++;
                Expect(")"); Expect(";");
                Append(sender, new(RootTaskI64.StepSleep, nanoseconds));
                continue;
            }
            if (Take("rt"))
            {
                Expect("cooperate"); Expect(";");
                Append(sender, new(RootTaskI64.StepCooperate));
                continue;
            }
            if (Take("writech")) { Expect(channel); Expect(","); }
            else { Expect(channel); Expect("<<"); }
            Append(sender, new(RootTaskI64.StepWriteChannel, Value: Scalar(senderSlots)));
            writes++;
        }

        at++;
        Append(sender, new(RootTaskI64.StepComplete, Value: Scalar(senderSlots)));
        Expect("}"); Expect(";");

        var receiver = new List<TaskI64FrameStep>();
        var receiverSlots = NewSlots();
        ulong BindReceiver(string name)
        {
            if (name == channel || name == producerName ||
                !receiverSlots.TryAdd(name, receiverSlots.Count + 1))
                throw Error("channel read and join need distinct local bindings");
            return (ulong)receiverSlots[name];
        }

        int reads = 0;
        while (true)
        {
            string name;
            if (Take(channel))
            {
                Expect(">>"); Expect("val"); Take("int");
                name = Binding();
            }
            else
            {
                Expect("val"); Expect("int");
                name = Binding();
                Expect("=");
                if (Take("await"))
                {
                    Expect(producerName); Expect(";");
                    Append(receiver, new(RootTaskI64.StepJoinChannelProducer, BindReceiver(name)));
                    break;
                }
                Expect("readch"); Expect(channel);
            }
            Expect(";");
            Append(receiver, new(RootTaskI64.StepReadChannel, BindReceiver(name)));
            reads++;
        }

        if (writes == 0 || writes != reads)
            throw Error("the closed channel requires one matched read for each write before the join");
        if (!Take("^")) Expect("return");
        Append(receiver, new(RootTaskI64.StepComplete, Value: Scalar(receiverSlots)));
        Expect("}");
        if (at != tokens.Count) throw Error("trailing source");
        return new VerifiedChannelTaskI64Program(capacity, receiver, sender);
    }
}
