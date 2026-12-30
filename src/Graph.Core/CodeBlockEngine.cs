using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Graph.Core;

/// <summary>
/// Safe deterministic expression evaluator for CodeBlock and Formula nodes.
/// Supports arithmetic, comparisons, logic, ternaries, lists, Dynamo-style ranges (a..b..step),
/// strings, math functions, and optional x/y variables. No I/O, network, or reflection.
/// </summary>
public static class CodeBlockEngine
{
    public const int MaxExpressionLength = 2048;
    public const int MaxOperations = 2048;
    public const int MaxDepth = 64;

    public static object Evaluate(string expression, string nodeId = "", double? x = null, double? y = null)
    {
        if (expression == null)
            throw new GraphException($"Пустое выражение в узле «{nodeId}».", "code_block_syntax", nodeId);
        string src = expression.Trim();
        if (src.Length == 0)
            throw new GraphException($"Введите выражение в узле «{nodeId}».", "code_block_syntax", nodeId);
        if (src.Length > MaxExpressionLength)
            throw new GraphException($"Выражение в узле «{nodeId}» длиннее {MaxExpressionLength} символов.", "code_block_limit", nodeId);

        var tokens = Tokenize(src, nodeId);
        var vars = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["pi"] = Math.PI,
            ["e"] = Math.E
        };
        if (x.HasValue) vars["x"] = x.Value;
        if (y.HasValue) vars["y"] = y.Value;

        var parser = new Parser(tokens, vars, nodeId);
        object value = parser.ParseExpression();
        // Allow optional trailing semicolon.
        if (parser.Peek().Kind == TokenKind.Semicolon) parser.Next();
        if (parser.Peek().Kind != TokenKind.End)
            throw new GraphException($"Неожиданный токен «{parser.Peek().Text}» в узле «{nodeId}».", "code_block_syntax", nodeId);
        if (value is double d && !double.IsFinite(d))
            throw new GraphException($"Переполнение в выражении узла «{nodeId}».", "overflow", nodeId);
        return value;
    }

    private enum TokenKind
    {
        End, Number, String, Identifier,
        Plus, Minus, Star, Slash, Percent, Caret,
        EqEq, BangEq, Lt, LtEq, Gt, GtEq,
        AndAnd, OrOr, Bang, Question, Colon,
        Comma, DotDot, Semicolon,
        LParen, RParen, LBracket, RBracket
    }

    private readonly record struct Token(TokenKind Kind, string Text, double NumValue = 0);

    private static List<Token> Tokenize(string src, string nodeId)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < src.Length)
        {
            char c = src[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (char.IsDigit(c) || (c == '.' && i + 1 < src.Length && char.IsDigit(src[i + 1])))
            {
                int start = i;
                bool hasDot = false;
                while (i < src.Length)
                {
                    char ch = src[i];
                    if (char.IsDigit(ch)) { i++; }
                    else if (ch == '.' && !hasDot && !(i + 1 < src.Length && src[i + 1] == '.'))
                    {
                        hasDot = true; i++;
                    }
                    else break;
                }
                string raw = src.Substring(start, i - start);
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d))
                    throw new GraphException($"Недопустимое число «{raw}» в узле «{nodeId}».", "code_block_syntax", nodeId);
                tokens.Add(new Token(TokenKind.Number, raw, d));
                continue;
            }

            if (c == '"' || c == '\'')
            {
                char quote = c;
                i++;
                var sb = new StringBuilder();
                bool closed = false;
                while (i < src.Length)
                {
                    char ch = src[i++];
                    if (ch == '\\' && i < src.Length)
                    {
                        char esc = src[i++];
                        sb.Append(esc switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => esc });
                    }
                    else if (ch == quote) { closed = true; break; }
                    else sb.Append(ch);
                }
                if (!closed)
                    throw new GraphException($"Незакрытая строка в узле «{nodeId}».", "code_block_syntax", nodeId);
                tokens.Add(new Token(TokenKind.String, sb.ToString()));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] == '_')) i++;
                tokens.Add(new Token(TokenKind.Identifier, src.Substring(start, i - start)));
                continue;
            }

            if (i + 1 < src.Length)
            {
                string two = src.Substring(i, 2);
                TokenKind? tk2 = two switch
                {
                    ".." => TokenKind.DotDot,
                    "==" => TokenKind.EqEq,
                    "!=" => TokenKind.BangEq,
                    "<=" => TokenKind.LtEq,
                    ">=" => TokenKind.GtEq,
                    "&&" => TokenKind.AndAnd,
                    "||" => TokenKind.OrOr,
                    _ => null
                };
                if (tk2.HasValue)
                {
                    tokens.Add(new Token(tk2.Value, two));
                    i += 2;
                    continue;
                }
            }

            TokenKind tk1 = c switch
            {
                '+' => TokenKind.Plus,
                '-' => TokenKind.Minus,
                '*' => TokenKind.Star,
                '/' => TokenKind.Slash,
                '%' => TokenKind.Percent,
                '^' => TokenKind.Caret,
                '<' => TokenKind.Lt,
                '>' => TokenKind.Gt,
                '!' => TokenKind.Bang,
                '?' => TokenKind.Question,
                ':' => TokenKind.Colon,
                ',' => TokenKind.Comma,
                ';' => TokenKind.Semicolon,
                '(' => TokenKind.LParen,
                ')' => TokenKind.RParen,
                '[' => TokenKind.LBracket,
                ']' => TokenKind.RBracket,
                _ => throw new GraphException($"Недопустимый символ «{c}» в выражении узла «{nodeId}».", "code_block_syntax", nodeId)
            };
            tokens.Add(new Token(tk1, c.ToString()));
            i++;
        }
        tokens.Add(new Token(TokenKind.End, ""));
        return tokens;
    }

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private readonly Dictionary<string, object> _vars;
        private readonly string _nodeId;
        private int _pos;
        private int _ops;
        private int _depth;

        public Parser(List<Token> tokens, Dictionary<string, object> vars, string nodeId)
        {
            _tokens = tokens;
            _vars = vars;
            _nodeId = nodeId;
        }

        public Token Peek() => _tokens[_pos];
        public Token Next() => _tokens[_pos++];
        private bool Match(TokenKind k)
        {
            if (Peek().Kind != k) return false;
            _pos++;
            return true;
        }

        private void Tick()
        {
            if (++_ops > MaxOperations)
                throw new GraphException($"Превышен лимит операций ({MaxOperations}) в узле «{_nodeId}».", "code_block_limit", _nodeId);
        }

        public object ParseExpression()
        {
            if (++_depth > MaxDepth)
                throw new GraphException($"Превышена глубина выражения ({MaxDepth}) в узле «{_nodeId}».", "code_block_limit", _nodeId);
            try { return ParseTernary(); }
            finally { _depth--; }
        }

        private object ParseTernary()
        {
            object cond = ParseOr();
            if (!Match(TokenKind.Question)) return cond;
            bool b = AsBool(cond);
            object whenTrue = ParseExpression();
            if (!Match(TokenKind.Colon))
                throw new GraphException($"Ожидался ':' в тернарном выражении узла «{_nodeId}».", "code_block_syntax", _nodeId);
            object whenFalse = ParseExpression();
            return b ? whenTrue : whenFalse;
        }

        private object ParseOr()
        {
            object left = ParseAnd();
            while (Match(TokenKind.OrOr)) { Tick(); left = AsBool(left) | AsBool(ParseAnd()); }
            return left;
        }

        private object ParseAnd()
        {
            object left = ParseEquality();
            while (Match(TokenKind.AndAnd)) { Tick(); left = AsBool(left) & AsBool(ParseEquality()); }
            return left;
        }

        private object ParseEquality()
        {
            object left = ParseComparison();
            while (true)
            {
                if (Match(TokenKind.EqEq)) { Tick(); left = AreEqual(left, ParseComparison()); }
                else if (Match(TokenKind.BangEq)) { Tick(); left = !AreEqual(left, ParseComparison()); }
                else return left;
            }
        }

        private object ParseComparison()
        {
            object left = ParseRange();
            while (true)
            {
                if (Match(TokenKind.Lt)) { Tick(); left = AsNum(left) < AsNum(ParseRange()); }
                else if (Match(TokenKind.LtEq)) { Tick(); left = AsNum(left) <= AsNum(ParseRange()); }
                else if (Match(TokenKind.Gt)) { Tick(); left = AsNum(left) > AsNum(ParseRange()); }
                else if (Match(TokenKind.GtEq)) { Tick(); left = AsNum(left) >= AsNum(ParseRange()); }
                else return left;
            }
        }

        private object ParseRange()
        {
            object startObj = ParseAdditive();
            if (!Match(TokenKind.DotDot)) return startObj;
            Tick();
            double start = AsNum(startObj);
            double end = AsNum(ParseAdditive());
            double step;
            if (Match(TokenKind.DotDot))
            {
                Tick();
                step = AsNum(ParseAdditive());
                if (!double.IsFinite(step) || Math.Abs(step) < 1e-12)
                    throw new GraphException($"Недопустимый шаг диапазона в узле «{_nodeId}».", "code_block_syntax", _nodeId);
            }
            else
            {
                step = start <= end ? 1.0 : -1.0;
            }

            if ((end > start && step < 0) || (end < start && step > 0))
                return Array.AsReadOnly(Array.Empty<double>());

            var list = new List<double>();
            double eps = Math.Abs(step) * 1e-9;
            for (int k = 0; ; k++)
            {
                double val = start + k * step;
                if ((step > 0 && val > end + eps) || (step < 0 && val < end - eps)) break;
                if (!double.IsFinite(val))
                    throw new GraphException($"Переполнение диапазона в узле «{_nodeId}».", "overflow", _nodeId);
                list.Add(Math.Round(val, 12));
                if (list.Count > GraphEngine.MaxCollectionItems)
                    throw new GraphException($"Превышен предел в {GraphEngine.MaxCollectionItems} элементов диапазона в узле «{_nodeId}».", "range_limit", _nodeId);
            }
            return list.AsReadOnly();
        }

        private object ParseAdditive()
        {
            object left = ParseMultiplicative();
            while (true)
            {
                if (Match(TokenKind.Plus))
                {
                    Tick();
                    object right = ParseMultiplicative();
                    if (left is string ls || right is string rs)
                        left = FormatPart(left) + FormatPart(right);
                    else
                        left = AsNum(left) + AsNum(right);
                }
                else if (Match(TokenKind.Minus)) { Tick(); left = AsNum(left) - AsNum(ParseMultiplicative()); }
                else return left;
            }
        }

        private object ParseMultiplicative()
        {
            object left = ParsePower();
            while (true)
            {
                if (Match(TokenKind.Star)) { Tick(); left = AsNum(left) * AsNum(ParsePower()); }
                else if (Match(TokenKind.Slash))
                {
                    Tick();
                    double b = AsNum(ParsePower());
                    if (b == 0) throw new GraphException($"Деление на ноль в узле «{_nodeId}».", "divide_by_zero", _nodeId);
                    left = AsNum(left) / b;
                }
                else if (Match(TokenKind.Percent))
                {
                    Tick();
                    double b = AsNum(ParsePower());
                    if (b == 0) throw new GraphException($"Деление на ноль в узле «{_nodeId}».", "divide_by_zero", _nodeId);
                    left = AsNum(left) % b;
                }
                else return left;
            }
        }

        private object ParsePower()
        {
            object left = ParseUnary();
            if (Match(TokenKind.Caret))
            {
                Tick();
                double exp = AsNum(ParseRecursive(ParsePower)); // Right-associative, bounded depth
                left = Math.Pow(AsNum(left), exp);
            }
            return left;
        }

        private object ParseUnary()
        {
            if (Match(TokenKind.Minus)) { Tick(); return -AsNum(ParseRecursive(ParseUnary)); }
            if (Match(TokenKind.Plus)) { Tick(); return AsNum(ParseRecursive(ParseUnary)); }
            if (Match(TokenKind.Bang)) { Tick(); return !AsBool(ParseRecursive(ParseUnary)); }
            return ParsePrimary();
        }

        private object ParseRecursive(Func<object> parse)
        {
            if (++_depth > MaxDepth)
                throw new GraphException($"Превышена глубина выражения ({MaxDepth}) в узле «{_nodeId}».", "code_block_limit", _nodeId);
            try { return parse(); }
            finally { _depth--; }
        }

        private object ParsePrimary()
        {
            Token tok = Next();
            switch (tok.Kind)
            {
                case TokenKind.Number:
                    return tok.NumValue;
                case TokenKind.String:
                    return tok.Text;
                case TokenKind.LParen:
                {
                    object inner = ParseExpression();
                    if (!Match(TokenKind.RParen))
                        throw new GraphException($"Ожидалась ')' в узле «{_nodeId}».", "code_block_syntax", _nodeId);
                    return inner;
                }
                case TokenKind.LBracket:
                {
                    var nums = new List<double>();
                    bool allNumbers = true;
                    var rawItems = new List<object>();
                    if (!Match(TokenKind.RBracket))
                    {
                        do
                        {
                            object item = ParseExpression();
                            rawItems.Add(item);
                            if (item is double d) nums.Add(d);
                            else allNumbers = false;
                            if (rawItems.Count > GraphEngine.MaxCollectionItems)
                                throw new GraphException($"Превышен предел списка в узле «{_nodeId}».", "range_limit", _nodeId);
                        } while (Match(TokenKind.Comma));
                        if (!Match(TokenKind.RBracket))
                            throw new GraphException($"Ожидалась ']' в узле «{_nodeId}».", "code_block_syntax", _nodeId);
                    }
                    return allNumbers ? (object)nums.AsReadOnly() : rawItems.AsReadOnly();
                }
                case TokenKind.Identifier:
                {
                    if (tok.Text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                    if (tok.Text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                    if (Match(TokenKind.LParen))
                    {
                        var args = new List<object>();
                        if (!Match(TokenKind.RParen))
                        {
                            do { args.Add(ParseExpression()); } while (Match(TokenKind.Comma));
                            if (!Match(TokenKind.RParen))
                                throw new GraphException($"Ожидалась ')' после аргументов «{tok.Text}» в узле «{_nodeId}».", "code_block_syntax", _nodeId);
                        }
                        Tick();
                        return CallFunction(tok.Text, args);
                    }
                    if (_vars.TryGetValue(tok.Text, out var val)) return val;
                    throw new GraphException($"Неизвестный идентификатор «{tok.Text}» в узле «{_nodeId}».", "unknown_identifier", _nodeId);
                }
                default:
                    throw new GraphException($"Неожиданный токен «{tok.Text}» в узле «{_nodeId}».", "code_block_syntax", _nodeId);
            }
        }

        private object CallFunction(string name, List<object> args)
        {
            string fn = name.ToLowerInvariant();
            double Need1()
            {
                if (args.Count != 1) throw new GraphException($"Функция «{name}» ожидает 1 аргумент в узле «{_nodeId}».", "code_block_syntax", _nodeId);
                return AsNum(args[0]);
            }
            double[] Need2()
            {
                if (args.Count != 2) throw new GraphException($"Функция «{name}» ожидает 2 аргумента в узле «{_nodeId}».", "code_block_syntax", _nodeId);
                return new[] { AsNum(args[0]), AsNum(args[1]) };
            }
            return fn switch
            {
                "sin" => Math.Sin(Need1() * Math.PI / 180.0),
                "cos" => Math.Cos(Need1() * Math.PI / 180.0),
                "tan" => Math.Tan(Need1() * Math.PI / 180.0),
                "sqrt" => Need1() is >= 0 and var v ? Math.Sqrt(v) : throw new GraphException($"Квадратный корень из отрицательного числа в узле «{_nodeId}».", "invalid_dimension", _nodeId),
                "abs" => Math.Abs(Need1()),
                "round" => args.Count == 1 ? Math.Round(AsNum(args[0]), MidpointRounding.AwayFromZero)
                    : args.Count == 2 ? Math.Round(AsNum(args[0]), (int)Math.Clamp(AsNum(args[1]), 0, 12), MidpointRounding.AwayFromZero)
                    : throw new GraphException($"Функция round ожидает 1 или 2 аргумента в узле «{_nodeId}».", "code_block_syntax", _nodeId),
                "floor" => Math.Floor(Need1()),
                "ceil" => Math.Ceiling(Need1()),
                "min" => Need2() is var p ? Math.Min(p[0], p[1]) : 0,
                "max" => Need2() is var p ? Math.Max(p[0], p[1]) : 0,
                "pow" => Need2() is var p ? Math.Pow(p[0], p[1]) : 0,
                "clamp" => args.Count == 3
                    ? Math.Clamp(AsNum(args[0]), AsNum(args[1]), AsNum(args[2]))
                    : throw new GraphException($"Функция clamp ожидает 3 аргумента в узле «{_nodeId}».", "code_block_syntax", _nodeId),
                "len" => args.Count == 1
                    ? (double)(args[0] switch
                    {
                        string s => s.Length,
                        IReadOnlyCollection<double> dl => dl.Count,
                        IReadOnlyCollection<object> ol => ol.Count,
                        _ => throw new GraphException($"Функция len ожидает строку или список в узле «{_nodeId}».", "type_mismatch", _nodeId)
                    })
                    : throw new GraphException($"Функция len ожидает 1 аргумент в узле «{_nodeId}».", "code_block_syntax", _nodeId),
                _ => throw new GraphException($"Неизвестная функция «{name}» в узле «{_nodeId}».", "unknown_identifier", _nodeId)
            };
        }

        private double AsNum(object value) => value is double d ? d
            : throw new GraphException($"Ожидалось число в выражении узла «{_nodeId}».", "type_mismatch", _nodeId);

        private bool AsBool(object value) => value is bool b ? b
            : throw new GraphException($"Ожидалось логическое значение в выражении узла «{_nodeId}».", "type_mismatch", _nodeId);

        private static bool AreEqual(object a, object b) => (a, b) switch
        {
            (double da, double db) => Math.Abs(da - db) < 1e-12,
            (bool ba, bool bb) => ba == bb,
            (string sa, string sb) => string.Equals(sa, sb, StringComparison.Ordinal),
            _ => false
        };

        private static string FormatPart(object value) => value switch
        {
            double d => d.ToString("G7", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            string s => s,
            _ => value.ToString() ?? ""
        };
    }
}
