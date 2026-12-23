// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DbspNet.Sql.Parser;

namespace DbspNet.Sql.Flummi;

/// <summary>Parses a Flummi program (docs/design-flummi.md, The language).</summary>
internal sealed class FlummiParser
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "DECLARE", "LET", "EMIT", "STOP", "NOOP", "IF", "THEN", "ELSE", "LOOP", "BREAK", "CONTINUE", "FORK", "GATHER", "SYNC", "BY",
    };

    private readonly string _source;
    private int _offset;
    private int _line = 1;
    private int _lineStart;
    private int _loops;

    private FlummiParser(string source) => _source = source;

    /// <summary>The statement a program is.</summary>
    public static FlummiStatement Parse(string source)
    {
        var parser = new FlummiParser(source);
        parser.SkipSpace();
        var program = parser.Statement();
        return parser._offset == source.Length ? program : throw parser.Expected("the end of the program");
    }

    private SourcePosition Here => new(_line, _offset - _lineStart + 1, _offset);

    private FlummiStatement Statement()
    {
        var at = Here;
        if (Accept('{'))
        {
            var statements = new List<FlummiStatement>();
            do
            {
                statements.Add(Statement());
            }
            while (Accept(';'));
            Expect('}');
            return new BlockStatement(statements, at);
        }

        switch (PeekWord().ToUpperInvariant())
        {
            case "DECLARE":
                Word();
                var declared = Variables();
                Expect(':');
                var type = Box();
                return type.Variables.Count == 0
                    ? new DeclareStatement(declared, type, at)
                    : throw new FlummiException("a type reads no variables", type.At);
            case "LET":
                Word();
                return new LetStatement(Assignments(scalar: true), at);
            case "EMIT":
                Word();
                return new EmitStatement(Variables(), at);
            case "STOP":
                Word();
                return new StopStatement(at);
            case "NOOP":
                Word();
                return new NoopStatement(at);
            case "IF":
                Word();
                var condition = Scalar();
                ExpectWord("THEN");
                var then = Statement();
                return new IfStatement(condition, then, AcceptWord("ELSE") ? Statement() : null, at);
            case "LOOP":
                Word();
                _loops++;
                var body = Statement();
                _loops--;
                return new LoopStatement(body, at);
            case "BREAK" or "CONTINUE" when _loops == 0:
                throw new FlummiException($"{PeekWord().ToUpperInvariant()} outside a loop", at);
            case "BREAK":
                Word();
                return new BreakStatement(at);
            case "CONTINUE":
                Word();
                return new ContinueStatement(at);
            case "FORK":
                Word();
                var forked = Variables();
                CheckDistinct(forked);
                Expect('=');
                return new ForkStatement(forked, Box(), at);
            case "GATHER":
                Word();
                var gathered = AtVariable() ? Assignments(scalar: false) : [];
                return new GatherStatement(gathered, AcceptWord("BY") ? Variables() : [], at);
            case "SYNC":
                Word();
                return new SyncStatement(AcceptWord("BY") ? Variables() : [], at);
            default:
                throw Expected("a statement");
        }
    }

    private List<FlummiAssignment> Assignments(bool scalar)
    {
        var assignments = new List<FlummiAssignment>();
        do
        {
            var target = Variable();
            Expect('=');
            assignments.Add(new FlummiAssignment(target, scalar ? Scalar() : Box()));
        }
        while (Accept(','));
        CheckDistinct(assignments.Select(a => a.Target));
        return assignments;
    }

    private List<FlummiVariable> Variables()
    {
        var variables = new List<FlummiVariable>();
        do
        {
            variables.Add(Variable());
        }
        while (Accept(','));
        return variables;
    }

    private static void CheckDistinct(IEnumerable<FlummiVariable> variables)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variable in variables)
        {
            if (!seen.Add(variable.Name))
            {
                throw new FlummiException($"variable '{variable.Name}' is assigned twice at once", variable.At);
            }
        }
    }

    private bool AtVariable() => PeekWord() is { Length: > 0 } word && !Keywords.Contains(word);

    private FlummiVariable Variable()
    {
        var at = Here;
        return AtVariable() ? new FlummiVariable(Word(), at) : throw Expected("a variable");
    }

    // A variable is an expression too.
    private SqlBox Scalar()
    {
        var at = Here;
        return AtVariable() ? new SqlBox([string.Empty, string.Empty], [Variable()], at) : Box();
    }

    private SqlBox Box()
    {
        var at = Here;
        var end = _offset < _source.Length && _source[_offset] == '§' ? _source.IndexOf('§', _offset + 1) : -1;
        if (end < 0)
        {
            throw Expected(_offset < _source.Length && _source[_offset] == '§' ? "a closing §" : "§SQL§");
        }

        var first = _offset + 1;
        Advance(end + 1);
        SkipSpace();
        List<FlummiVariable>? positional = null;
        if (Accept('['))
        {
            positional = AtVariable() ? Variables() : [];
            Expect(']');
        }

        // {name} and {number} are variables; any other brace is SQL (a struct).
        var text = new List<string>();
        var variables = new List<FlummiVariable>();
        var from = first;
        for (var open = _source.IndexOf('{', first, end - first); open >= 0; open = _source.IndexOf('{', open + 1, end - open - 1))
        {
            var close = open + 1;
            while (close < end && IsWord(_source[close]))
            {
                close++;
            }

            if (close == end || close == open + 1 || _source[close] != '}')
            {
                continue;
            }

            var name = _source[(open + 1)..close];
            if (char.IsAsciiDigit(name[0]))
            {
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= (positional?.Count ?? 0))
                {
                    throw new FlummiException($"{{{name}}} names no variable of the list after the SQL, §…§[v, …]", PositionOf(open));
                }

                variables.Add(positional![index]);
            }
            else
            {
                variables.Add(new FlummiVariable(name, PositionOf(open + 1)));
            }

            text.Add(_source[from..open]);
            from = close + 1;
        }

        text.Add(_source[from..end]);
        text[0] = text[0].TrimStart();
        text[^1] = text[^1].TrimEnd();
        return text.Count == 1 && text[0].Length == 0 ? throw new FlummiException("empty SQL", at) : new SqlBox(text, variables, at);
    }

    private SourcePosition PositionOf(int offset)
    {
        var before = _source.AsSpan(0, offset);
        return new SourcePosition(before.Count('\n') + 1, offset - before.LastIndexOf('\n'), offset);
    }

    private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private string PeekWord()
    {
        var end = _offset;
        while (end < _source.Length && IsWord(_source[end]) && !(end == _offset && char.IsAsciiDigit(_source[end])))
        {
            end++;
        }

        return _source[_offset..end];
    }

    private string Word()
    {
        var word = PeekWord();
        Advance(_offset + word.Length);
        SkipSpace();
        return word;
    }

    private bool AcceptWord(string keyword)
    {
        if (!PeekWord().Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Word();
        return true;
    }

    private void ExpectWord(string keyword)
    {
        if (!AcceptWord(keyword))
        {
            throw Expected(keyword);
        }
    }

    private bool Accept(char c)
    {
        if (_offset >= _source.Length || _source[_offset] != c)
        {
            return false;
        }

        Advance(_offset + 1);
        SkipSpace();
        return true;
    }

    private void Expect(char c)
    {
        if (!Accept(c))
        {
            throw Expected($"'{c}'");
        }
    }

    private FlummiException Expected(string what)
    {
        var found = _offset == _source.Length ? "the end of the program"
            : PeekWord() is { Length: > 0 } word ? $"'{word}'"
            : $"'{_source[_offset]}'";
        return new FlummiException($"expected {what}, got {found}", Here);
    }

    private void SkipSpace()
    {
        while (_offset < _source.Length)
        {
            if (char.IsWhiteSpace(_source[_offset]))
            {
                Advance(_offset + 1);
            }
            else if (_source.AsSpan(_offset).StartsWith("--", StringComparison.Ordinal))
            {
                var end = _source.IndexOf('\n', _offset);
                Advance(end < 0 ? _source.Length : end);
            }
            else
            {
                return;
            }
        }
    }

    private void Advance(int to)
    {
        for (; _offset < to; _offset++)
        {
            if (_source[_offset] == '\n')
            {
                _line++;
                _lineStart = _offset + 1;
            }
        }
    }
}
