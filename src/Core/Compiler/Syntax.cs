using System.Globalization;
using System.Text;

namespace ScoStudio.Core.Compiler;

public readonly record struct Position(int Line, int Column);

public sealed record Diagnostic(Position At, string Message, bool IsError = true)
{
    public override string ToString() => $"{(IsError ? "error" : "warning")} at line {At.Line}, column {At.Column}: {Message}";
}

internal sealed class SyntaxException(Position at, string message) : Exception(message) { public Position At { get; } = at; }

internal enum TokenKind { Name, Int, Float, Text, Symbol, End }

internal readonly record struct Token(TokenKind Kind, string Text, Position At, int Int = 0, float Float = 0);

// ---- Tree --------------------------------------------------------------------------------------------------------

internal abstract record Node(Position At);

internal abstract record SExpr(Position At) : Node(At);
internal sealed record SInt(Position At, int Value) : SExpr(At);
internal sealed record SFloat(Position At, float Value) : SExpr(At);
internal sealed record SBool(Position At, bool Value) : SExpr(At);
internal sealed record SText(Position At, string Value) : SExpr(At);
internal sealed record SName(Position At, string Name) : SExpr(At);
internal sealed record SCall(Position At, string Name, List<SExpr> Args) : SExpr(At);
internal sealed record SMember(Position At, SExpr Base, string Name) : SExpr(At);
internal sealed record SIndex(Position At, SExpr Base, SExpr Index) : SExpr(At);
/// <param name="Op">One of ! - &amp; * (float) (int).</param>
internal sealed record SUnary(Position At, string Op, SExpr Value) : SExpr(At);
internal sealed record SBinary(Position At, string Op, SExpr Left, SExpr Right) : SExpr(At);

/// <param name="Lengths">Set for arrays and text labels: the number in the square brackets, outermost first.</param>
internal sealed record STypeName(Position At, string Name, int Stars) : Node(At);
internal sealed record SVariable(Position At, STypeName Type, string Name, SExpr? Length, SExpr? Initial, List<SExpr>? Items, bool IsConst) : SStmt(At);

internal abstract record SStmt(Position At) : Node(At);
internal sealed record SBlock(Position At, List<SStmt> Body) : SStmt(At);
internal sealed record SEvaluate(Position At, SExpr Value) : SStmt(At);
/// <param name="Op">Null for plain "=".</param>
internal sealed record SAssign(Position At, SExpr Target, string? Op, SExpr Value) : SStmt(At);
internal sealed record SIf(Position At, SExpr Condition, SStmt Then, SStmt? Else) : SStmt(At);
internal sealed record SWhile(Position At, SExpr Condition, SStmt Body, bool TestAtEnd) : SStmt(At);
internal sealed record SFor(Position At, SStmt? Start, SExpr? Condition, SStmt? Step, SStmt Body) : SStmt(At);
internal sealed record SCase(Position At, List<SExpr> Values, bool IsDefault, List<SStmt> Body) : Node(At);
internal sealed record SSwitch(Position At, SExpr Value, List<SCase> Cases) : SStmt(At);
internal sealed record SBreak(Position At) : SStmt(At);
internal sealed record SContinue(Position At) : SStmt(At);
internal sealed record SReturn(Position At, SExpr? Value) : SStmt(At);

internal sealed record SParameter(Position At, STypeName Type, string Name) : Node(At);
internal sealed record SFunction(Position At, STypeName Returns, string Name, List<SParameter> Parameters, List<SStmt> Body, Position End) : Node(At);
internal sealed record SProgram(List<SVariable> Variables, List<SFunction> Functions);

// ---- Lexer -------------------------------------------------------------------------------------------------------

internal static class Lexer
{
    private static readonly string[] Symbols =
        ["<<=", ">>=", "&&", "||", "==", "!=", "<=", ">=", "++", "--", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "->", "<<", ">>"];

    public static List<Token> Read(string source)
    {
        var tokens = new List<Token>();
        int i = 0, line = 1, lineStart = 0;
        while (true)
        {
            while (i < source.Length && char.IsWhiteSpace(source[i])) { if (source[i] == '\n') { line++; lineStart = i + 1; } i++; }
            var at = new Position(line, i - lineStart + 1);
            if (i >= source.Length) { tokens.Add(new Token(TokenKind.End, "end of file", at)); return tokens; }
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (c == '/' && next == '/') { while (i < source.Length && source[i] != '\n') i++; continue; }
            if (c == '/' && next == '*')
            {
                int end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) throw new SyntaxException(at, "This comment is never closed. Add */ at its end.");
                for (; i < end + 2; i++) if (source[i] == '\n') { line++; lineStart = i + 1; }
                continue;
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int s = i;
                while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_')) i++;
                tokens.Add(new Token(TokenKind.Name, source[s..i], at));
            }
            else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(next))) tokens.Add(Number(source, ref i, at));
            else if (c == '"') tokens.Add(Text(source, ref i, at));
            else
            {
                string symbol = Symbols.FirstOrDefault(s => string.CompareOrdinal(source, i, s, 0, s.Length) == 0) ?? c.ToString();
                if (symbol.Length == 1 && !"+-*/%=<>!&|^(){}[];,.:".Contains(c)) throw new SyntaxException(at, $"Unexpected character '{c}'.");
                tokens.Add(new Token(TokenKind.Symbol, symbol, at));
                i += symbol.Length;
            }
        }
    }

    private static Token Number(string source, ref int i, Position at)
    {
        int s = i;
        if (source[i] == '0' && i + 1 < source.Length && source[i + 1] is 'x' or 'X')
        {
            i += 2;
            while (i < source.Length && char.IsAsciiHexDigit(source[i])) i++;
            if (!uint.TryParse(source.AsSpan(s + 2, i - s - 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hex))
                throw new SyntaxException(at, "This hexadecimal number does not fit in 32 bits.");
            return new Token(TokenKind.Int, source[s..i], at, (int)hex);
        }
        bool isFloat = false;
        while (i < source.Length)
        {
            char c = source[i];
            if (c == '.') isFloat = true;
            else if (c is 'e' or 'E')
            {
                isFloat = true;
                if (i + 1 < source.Length && source[i + 1] is '+' or '-') i++;
            }
            else if (!char.IsAsciiDigit(c)) break;
            i++;
        }
        var digits = source.AsSpan(s, i - s);
        if (i < source.Length && source[i] is 'f' or 'F') { isFloat = true; i++; }
        if (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_')) throw new SyntaxException(at, "A name cannot start with a number.");
        if (isFloat)
            return float.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)
                ? new Token(TokenKind.Float, source[s..i], at, 0, f) : throw new SyntaxException(at, "This is not a valid number.");
        // 2147483648 is only valid behind a minus sign, which wraps it to the right value.
        return uint.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out uint n) && n <= 2147483648
            ? new Token(TokenKind.Int, source[s..i], at, (int)n) : throw new SyntaxException(at, "This number does not fit in 32 bits.");
    }

    private static Token Text(string source, ref int i, Position at)
    {
        var text = new StringBuilder();
        for (i++; ; i++)
        {
            if (i >= source.Length || source[i] == '\n') throw new SyntaxException(at, "This text is never closed. Add \" at its end.");
            char c = source[i];
            if (c == '"') { i++; break; }
            if (c == '\\')
            {
                i++;
                c = i < source.Length ? source[i] : '\0';
                c = c switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '"' or '\\' => c, _ => throw new SyntaxException(at, $"Unknown escape \\{c} in text.") };
            }
            if (c > 255) throw new SyntaxException(at, $"The game cannot store the character '{c}'.");
            text.Append(c);
        }
        if (text.Length > 254) throw new SyntaxException(at, "Text can be at most 254 characters long.");
        return new Token(TokenKind.Text, text.ToString(), at);
    }
}

// ---- Parser ------------------------------------------------------------------------------------------------------

internal sealed class Parser(List<Token> tokens)
{
    private static readonly HashSet<string> TypeNames = ["void", "int", "float", "bool", "char", "vec3"];
    private static readonly HashSet<string> Reserved =
        ["if", "else", "while", "do", "for", "switch", "case", "default", "break", "continue", "return", "const", "true", "false", "NULL", .. TypeNames];

    private int _at;

    private Token Peek => tokens[_at];
    private Token Take() => tokens[_at].Kind == TokenKind.End ? tokens[_at] : tokens[_at++];
    private bool Is(string text, int ahead = 0) =>
        _at + ahead < tokens.Count && tokens[_at + ahead] is { Kind: TokenKind.Symbol or TokenKind.Name } t && t.Text == text;
    private bool Accept(string text) { if (!Is(text)) return false; _at++; return true; }

    private Token Expect(string text, string? why = null)
    {
        if (Is(text)) return Take();
        // Point just past the previous token: that is where the missing piece belongs.
        var at = Peek.At;
        if (_at > 0 && text is ";" or ")" or "]") { var p = tokens[_at - 1]; at = new Position(p.At.Line, p.At.Column + p.Text.Length + (p.Kind == TokenKind.Text ? 2 : 0)); }
        throw new SyntaxException(at, $"Expected '{text}'{(why is null ? "" : " " + why)}, but found {Describe(Peek)}.");
    }

    private static string Describe(Token t) => t.Kind switch { TokenKind.End => "the end of the file", TokenKind.Text => "text", _ => $"'{t.Text}'" };

    private Token Name(string what)
    {
        var t = Peek;
        if (t.Kind != TokenKind.Name) throw new SyntaxException(t.At, $"Expected {what}, but found {Describe(t)}.");
        if (Reserved.Contains(t.Text)) throw new SyntaxException(t.At, $"'{t.Text}' is part of the language and cannot be used as {what}.");
        return Take();
    }

    public SProgram Program()
    {
        var variables = new List<SVariable>();
        var functions = new List<SFunction>();
        while (Peek.Kind != TokenKind.End)
        {
            bool isConst = Accept("const");
            if (!IsType()) throw new SyntaxException(Peek.At, $"Expected a variable or function, but found {Describe(Peek)}. Code must be inside a function.");
            var type = Type();
            var name = Name("a name");
            if (!isConst && Is("(")) functions.Add(Function(type, name));
            else { variables.AddRange(Variables(type, name, isConst)); Expect(";"); }
        }
        return new SProgram(variables, functions);
    }

    private bool IsType() => Peek.Kind == TokenKind.Name && TypeNames.Contains(Peek.Text);

    private STypeName Type()
    {
        var t = Take();
        int stars = 0;
        while (Accept("*")) stars++;
        return new STypeName(t.At, t.Text, stars);
    }

    private SFunction Function(STypeName returns, Token name)
    {
        Expect("(");
        var parameters = new List<SParameter>();
        if (Is("void") && Is(")", 1)) Take();
        while (!Is(")"))
        {
            if (parameters.Count > 0) Expect(",");
            if (!IsType()) throw new SyntaxException(Peek.At, $"Expected a parameter type, but found {Describe(Peek)}.");
            var type = Type();
            var p = Name("a parameter name");
            parameters.Add(new SParameter(p.At, type, p.Text));
        }
        Expect(")");
        var (body, end) = Braces("to start the function");
        return new SFunction(name.At, returns, name.Text, parameters, body, end);
    }

    private (List<SStmt>, Position) Braces(string why)
    {
        var open = Expect("{", why);
        var body = new List<SStmt>();
        while (!Is("}"))
        {
            if (Peek.Kind == TokenKind.End) throw new SyntaxException(open.At, "This { is never closed.");
            body.AddRange(Statement());
        }
        return (body, Take().At);
    }

    private IEnumerable<SVariable> Variables(STypeName type, Token name, bool isConst)
    {
        while (true)
        {
            SExpr? length = null, initial = null;
            List<SExpr>? items = null;
            bool sized = Accept("[");
            if (sized) { if (!Is("]")) length = Expression(); Expect("]"); }
            if (Accept("="))
            {
                if (Accept("{"))
                {
                    items = [];
                    while (!Is("}")) { items.Add(Expression()); if (!Accept(",")) break; }
                    Expect("}");
                }
                else initial = Expression();
            }
            if (sized && length is null)
                length = items is not null ? new SInt(name.At, items.Count) : throw new SyntaxException(name.At, "Put a size in the square brackets.");
            yield return new SVariable(name.At, type, name.Text, length, initial, items, isConst);
            if (!Accept(",")) yield break;
            name = Name("a variable name");
        }
    }

    private SStmt Single()
    {
        var at = Peek.At;
        var list = Statement();
        return list is [var only] and not [SVariable] ? only : list.Count == 0 ? new SBlock(at, []) : throw new SyntaxException(at, "Put { } around a variable declared here.");
    }

    private List<SStmt> Statement()
    {
        var t = Peek;
        if (Accept(";")) return [];
        if (Is("{")) return [new SBlock(t.At, Braces("").Item1)];
        if (Is("const") || IsType())
        {
            bool isConst = Accept("const");
            var type = Type();
            var list = Variables(type, Name("a variable name"), isConst).Cast<SStmt>().ToList();
            Expect(";");
            return list;
        }
        if (Accept("if"))
        {
            Expect("(");
            var condition = Expression();
            Expect(")");
            var then = Single();
            return [new SIf(t.At, condition, then, Accept("else") ? Single() : null)];
        }
        if (Accept("while"))
        {
            Expect("(");
            var condition = Expression();
            Expect(")");
            return [new SWhile(t.At, condition, Single(), false)];
        }
        if (Accept("do"))
        {
            var body = Single();
            Expect("while", "after the body of do");
            Expect("(");
            var condition = Expression();
            Expect(")");
            Expect(";");
            return [new SWhile(t.At, condition, body, true)];
        }
        if (Accept("for"))
        {
            Expect("(");
            SStmt? start = null, step = null;
            SExpr? condition = null;
            if (!Is(";"))
            {
                if (IsType())
                {
                    var type = Type();
                    var list = Variables(type, Name("a variable name"), false).ToList();
                    start = list.Count == 1 ? list[0] : throw new SyntaxException(t.At, "Declare only one variable in a for loop.");
                }
                else start = Simple();
            }
            Expect(";");
            if (!Is(";")) condition = Expression();
            Expect(";");
            if (!Is(")")) step = Simple();
            Expect(")");
            return [new SFor(t.At, start, condition, step, Single())];
        }
        if (Accept("switch")) return [Switch(t.At)];
        if (Accept("break")) { Expect(";"); return [new SBreak(t.At)]; }
        if (Accept("continue")) { Expect(";"); return [new SContinue(t.At)]; }
        if (Accept("return"))
        {
            var value = Is(";") ? null : Expression();
            Expect(";");
            return [new SReturn(t.At, value)];
        }
        var simple = Simple();
        Expect(";");
        return [simple];
    }

    private SSwitch Switch(Position at)
    {
        Expect("(");
        var value = Expression();
        Expect(")");
        Expect("{");
        var cases = new List<SCase>();
        while (!Accept("}"))
        {
            var start = Peek.At;
            var values = new List<SExpr>();
            bool isDefault = false;
            while (Is("case") || Is("default"))
            {
                if (Accept("default")) isDefault = true; else { Take(); values.Add(Expression()); }
                Expect(":");
            }
            if (values.Count == 0 && !isDefault) throw new SyntaxException(start, $"Expected 'case' or 'default', but found {Describe(Peek)}.");
            var body = new List<SStmt>();
            while (!Is("case") && !Is("default") && !Is("}"))
            {
                if (Peek.Kind == TokenKind.End) throw new SyntaxException(at, "This switch is never closed.");
                body.AddRange(Statement());
            }
            cases.Add(new SCase(start, values, isDefault, body));
        }
        return new SSwitch(at, value, cases);
    }

    /// <summary>An assignment, ++/--, or a call.</summary>
    private SStmt Simple()
    {
        var at = Peek.At;
        if (Is("++") || Is("--")) { string op = Take().Text[..1]; return new SAssign(at, Unary(), op, new SInt(at, 1)); }
        var target = Expression();
        if (Is("++") || Is("--")) return new SAssign(at, target, Take().Text[..1], new SInt(at, 1));
        if (Accept("=")) return new SAssign(at, target, null, Expression());
        if (Peek is { Kind: TokenKind.Symbol, Text: "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" }) return new SAssign(at, target, Take().Text[..1], Expression());
        return target is SCall ? new SEvaluate(at, target) : throw new SyntaxException(at, "This line does nothing. Expected an assignment or a call.");
    }

    private static readonly string[][] Levels = [["||"], ["&&"], ["|"], ["^"], ["&"], ["==", "!="], ["<", "<=", ">", ">="], ["+", "-"], ["*", "/", "%"]];

    private SExpr Expression(int level = 0)
    {
        if (level == Levels.Length) return Unary();
        var left = Expression(level + 1);
        while (Peek.Kind == TokenKind.Symbol && Levels[level].Contains(Peek.Text))
        {
            var op = Take();
            left = new SBinary(op.At, op.Text, left, Expression(level + 1));
        }
        if (level == 0 && Peek is { Kind: TokenKind.Symbol, Text: "=" }) return left; // the caller handles assignment
        return left;
    }

    private SExpr Unary()
    {
        var t = Peek;
        if (t.Kind == TokenKind.Symbol && t.Text is "!" or "-" or "&" or "*") { Take(); return new SUnary(t.At, t.Text, Unary()); }
        if (Is("(") && (Is("float", 1) || Is("int", 1)) && Is(")", 2))
        {
            Take();
            string type = Take().Text;
            Take();
            return new SUnary(t.At, $"({type})", Unary());
        }
        return Postfix();
    }

    private SExpr Postfix()
    {
        var e = Primary();
        while (true)
        {
            var at = Peek.At;
            if (Accept("[")) { var index = Expression(); Expect("]"); e = new SIndex(at, e, index); }
            else if (Accept(".")) e = new SMember(at, e, Take().Text);
            else if (Accept("->")) e = new SMember(at, new SUnary(at, "*", e), Take().Text);
            else return e;
        }
    }

    private SExpr Primary()
    {
        var t = Peek;
        switch (t.Kind)
        {
            case TokenKind.Int: Take(); return new SInt(t.At, t.Int);
            case TokenKind.Float: Take(); return new SFloat(t.At, t.Float);
            case TokenKind.Text: Take(); return new SText(t.At, t.Text);
            case TokenKind.Name when t.Text is "true" or "false": Take(); return new SBool(t.At, t.Text == "true");
            case TokenKind.Name when t.Text == "NULL": Take(); return new SInt(t.At, 0);
            case TokenKind.Name when t.Text == "vec3" || !Reserved.Contains(t.Text):
                Take();
                if (!Accept("(")) return new SName(t.At, t.Text);
                var args = new List<SExpr>();
                while (!Is(")"))
                {
                    if (args.Count > 0) Expect(",");
                    args.Add(Expression());
                }
                Take();
                return new SCall(t.At, t.Text, args);
            default:
                if (Accept("(")) { var inner = Expression(); Expect(")"); return inner; }
                throw new SyntaxException(t.At, $"Expected a value, but found {Describe(t)}.");
        }
    }
}
