namespace Atto.Cil.Compiler;

internal sealed partial class Parser
{
    // Offsets belong to the original token stream only. Rewritten nominal
    // records and contextual source do not carry lexical whitespace facts.
    private bool LineBreak(int first, int last) =>
        _source.AsSpan(_offsets[first], _offsets[last] - _offsets[first]).IndexOfAny('\r', '\n') >= 0;

    private bool TouchesNext(int token) =>
        _offsets[token] + _tokens[token].Length == _offsets[token + 1];

    private bool LabelAt(int token)
    {
        if (token + 1 >= _tokens.Count || LineBreak(token, token + 1)) return false;
        if (_tokens[token] == ":") return TouchesNext(token);
        return (_tokens[token][0] is >= 'a' and <= 'z' or '_') &&
            (_tokens[token + 1] == "=" || _tokens[token + 1] == ":" && TouchesNext(token));
    }

    private int LineStart(int offset)
    {
        int newline = _source.AsSpan(0, offset).LastIndexOfAny('\r', '\n');
        return newline + 1;
    }

    // A positional expression may lead a named call. Ignore labels inside
    // nested parentheses and leave ordinary arithmetic to ParseExpr.
    private bool StartsNamedRoot(out int indent)
    {
        indent = 0;
        if (!_originalTokenStream || _position + 2 >= _tokens.Count ||
            Peek[0] is not (>= 'a' and <= 'z' or '_') || TouchesNext(_position)) return false;
        int first = _position + 1;
        if (LineBreak(_position, first))
        {
            if (!LabelAt(first)) return false;
            int begin = LineStart(_offsets[_position]);
            int nonSpace = begin;
            while (_source[nonSpace] is ' ' or '\t') nonSpace++;
            indent = _offsets[first] - LineStart(_offsets[first]);
            return indent > nonSpace - begin;
        }
        if (LabelAt(first)) return true;
        if (!char.IsAsciiLetterOrDigit(_tokens[first][0]) && _tokens[first][0] is not ('_' or '('))
            return false;
        int depth = 0;
        for (int i = first; i < _tokens.Count - 1; i++)
        {
            if (LineBreak(i - 1, i)) return false;
            if (depth == 0 && i > first && !TouchesNext(i - 1) && LabelAt(i)) return true;
            switch (_tokens[i])
            {
                case "(": depth++; break;
                case ")": if (--depth < 0) return false; break;
                case "," or "=" when depth == 0: return false;
                case "{" or "}" or ";": return false;
            }
        }
        return false;
    }

    private Expression ParseScalarRoot(int depth, out bool bare)
    {
        if (depth > 32) throw new CompilerError("E_LIMIT", "expression nesting limit");
        bare = StartsNamedRoot(out int indent);
        if (!bare) return ParseExpr(0, depth);
        string name = Name();
        List<Expression> args = [];
        bool named = false;
        do
        {
            if (args.Count == 8) throw new CompilerError("E_LIMIT", "8 call arguments");
            int start = _position;
            if (LabelAt(start))
            {
                named = true;
                if (Peek == ":") args.Add(Shorthand());
                else
                {
                    string label = Name();
                    if (!Eat("=")) Require(":");
                    if (Peek == "=") throw new CompilerError("E_PAIR_UNSUPPORTED", "Pair is not a named argument");
                    if (Peek is ";" or ")" or "}" or "," or "<eof>" || LineBreak(start, _position))
                        throw new CompilerError("E_NAMED_MISSING", label);
                    args.Add(new NamedActual(label, ParseExpr(0, depth + 1)));
                }
            }
            else if (args.Count == 0) args.Add(ParseExpr(0, depth + 1));
            else throw new CompilerError("E_NAMED_ORDER", "positional argument after named argument");

            if (args[^1] is NamedActual actual && args.Take(args.Count - 1).OfType<NamedActual>().Any(a => a.Name == actual.Name))
                throw new CompilerError("E_NAMED_DUPLICATE", actual.Name);
            if (LineBreak(start, _position - 1))
                throw new CompilerError("E_NAMED_LINE", "argument spans lines");
            if (Peek is ";" or ")" or "}" or "<eof>") break;
            if (LineBreak(_position - 1, _position))
            {
                if (indent == 0 || _offsets[_position] - LineStart(_offsets[_position]) != indent) break;
            }
            else if (Peek == "," && !LabelAt(_position + 1))
                throw new CompilerError("E_NAMED_ORDER", "positional argument after named argument");
            else if (indent != 0 || TouchesNext(_position - 1) || Peek == ",")
                throw new CompilerError("E_NAMED_LINE", "expected a separated named argument");
        } while (true);
        if (!named) throw new CompilerError("E_NAMED_LINE", "expected named argument");
        return new Call(name, args);
    }

    // The direct scalar profile only has integer parameters and locals.
    // Arg is checked for lexical resolution and type by the normal call walk.
    private NamedActual Shorthand()
    {
        if (!_originalTokenStream || !TouchesNext(_position))
            throw new CompilerError("E_NAMED_LINE", "expected :name");
        Require(":");
        var label = Name();
        return new NamedActual(label, new Arg(label));
    }
}
