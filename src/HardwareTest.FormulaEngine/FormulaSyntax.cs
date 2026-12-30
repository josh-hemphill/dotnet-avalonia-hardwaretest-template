using System.Buffers;
using Parlot.Fluent;

using static Parlot.Fluent.Parsers;

namespace HardwareTest.FormulaEngine;

/// Parses formula text. Unknown names and stray text are refused.
/// Each line may name a value (`peak = max(VDC)`); the last line is the result.
/// A line ends at a line break or `;`, except inside brackets.
public static class FormulaSyntax
{
    public const int MaxLength = 2000;
    /// Brackets and chained operators each deepen the call stack, and an overflow would end the worker process.
    /// Together these limits stay under 512 KB; a Windows thread has 1.5 MB.
    public const int MaxNesting = 32;
    public const int MaxLineOperators = 100;

    private static readonly SearchValues<char> ControlCharacters
        = SearchValues.Create([.. Enumerable.Range(0, 256).Select(code => (char)code).Where(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r'))]);

    private static readonly Parser<FormulaExpr> ExpressionParser = BuildParser().Compile();

    public static FormulaAst Parse(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) throw Fail("formula is empty");
        if (source.Length > MaxLength) throw Fail($"formula is longer than {MaxLength} characters");
        // A saved plan would not keep such a character.
        if (source.AsSpan().IndexOfAny(ControlCharacters) is >= 0 and var control) throw Fail($"invalid character at position {control}");

        var lines = Lines(source);
        if (lines.Count == 0) throw Fail("formula is empty");
        var definitions = new List<FormulaDefinition>();
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < lines.Count - 1; index++)
        {
            var (start, text) = lines[index];
            if (DefinitionName(text) is not { } name)
                throw Fail($"line {LineNumber(source, start)} must name a value, such as 'peak = max(VDC)'; only the last line is the result");
            var definition = new FormulaDefinition(name, ParseExpression(source, start + text.IndexOf('=') + 1, start + text.Length));
            read.UnionWith(FormulaExprWalk.Identifiers(definition.Value));
            if (FormulaFunctions.IsReserved(name)) throw Fail($"'{name}' is a function name; choose another name");
            if (definitions.Any(earlier => string.Equals(earlier.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw Fail($"'{name}' is already defined; choose another name");
            if (read.Contains(name)) throw Fail($"'{name}' is used before it is defined");
            definitions.Add(definition);
        }

        var (resultStart, result) = lines[^1];
        if (DefinitionName(result) is { } last)
            throw Fail($"the last line must be the result; '{last} = …' only names a value (use == to compare)");
        return new FormulaAst(ParseExpression(source, resultStart, resultStart + result.Length)) { Definitions = definitions };
    }

    /// As an editor counts them, with empty lines and those inside brackets.
    private static int LineNumber(string source, int position) => source[..position].ReplaceLineEndings("\n").AsSpan().Count('\n') + 1;

    private static FormulaExpr ParseExpression(string source, int start, int end)
    {
        // Blank out everything else so reported positions refer to the engineer's own text.
        var text = new string(' ', start) + source[start..end];
        if (string.IsNullOrWhiteSpace(text)) throw Fail($"expected an expression at position {start}");
        if (!ExpressionParser.TryParse(text, out var expression, out var error))
        {
            throw Fail($"invalid syntax at position {error?.Position.Offset ?? end}"
                + (HasSingleEquals(source.AsSpan(start, end - start)) ? " (use == to compare)" : ""));
        }

        return expression;
    }

    private static bool HasSingleEquals(ReadOnlySpan<char> text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is '<' or '>' or '!' or '=' && index + 1 < text.Length && text[index + 1] == '=') index++;
            else if (text[index] == '=') return true;
        }

        return false;
    }

    /// The name when a line reads `name = …`; null for an expression such as `a == b`.
    private static string? DefinitionName(string line)
    {
        var equals = line.IndexOf('=');
        if (equals <= 0 || (equals + 1 < line.Length && line[equals + 1] == '=')) return null;
        var name = line[..equals].Trim();
        return name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_')
            && name.All(c => char.IsLetterOrDigit(c) || c == '_') ? name : null;
    }

    private static List<(int Start, string Text)> Lines(string source)
    {
        var lines = new List<(int, string)>();
        var (depth, opened) = (0, 0);
        var operators = 0;
        var inVector = false;
        var start = 0;
        for (var index = 0; index <= source.Length; index++)
        {
            var c = index < source.Length ? source[index] : '\n';
            if (c is '(' or '[' && ++depth > MaxNesting) throw Fail($"brackets are nested more than {MaxNesting} deep");
            if (c is '(' or '[' && depth == 1) opened = index;
            if (c is ')' or ']') depth = Math.Max(0, depth - 1);
            if (c is '[' or ']') inVector = c == '[';
            var repeated = c is '&' or '|' && index > 0 && source[index - 1] == c;
            if (!inVector && !repeated && c is '+' or '-' or '*' or '/' or '^' or '&' or '|' && ++operators > MaxLineOperators)
                throw Fail($"one line has more than {MaxLineOperators} operators; name part of it on its own line");
            if (index < source.Length && (c is not ('\n' or '\r' or ';') || depth > 0)) continue;
            var text = source[start..index];
            var trimmed = text.TrimStart();
            if (trimmed.Length > 0) lines.Add((start + text.Length - trimmed.Length, trimmed.TrimEnd()));
            start = index + 1;
            operators = 0;
        }

        // The following lines were read as part of the bracket, so any other message would mislead.
        if (depth > 0) throw Fail($"the bracket at position {opened} is not closed");
        return lines;
    }

    private static Parser<FormulaExpr> BuildParser()
    {
        var expression = Deferred<FormulaExpr>();
        var unary = Deferred<FormulaExpr>();

        var segment = Literals.Identifier(
            static c => char.IsLetter(c) || c == '_',
            static c => char.IsLetterOrDigit(c) || c == '_');
        var identifier = SkipWhiteSpace(segment
            .And(ZeroOrMany(Literals.Char('.').SkipAnd(segment)))
            .Then(static value => string.Join('.', new[] { value.Item1.ToString() }.Concat(value.Item2.Select(x => x.ToString())))));

        const NumberOptions UnsignedFloat = NumberOptions.AllowDecimalSeparator | NumberOptions.AllowExponent;
        var unsignedNumber = SkipWhiteSpace(
            Literals.Number<double>(UnsignedFloat)
                .WhenNotFollowedBy(Literals.Char('.')));
        var number = unsignedNumber
            .Then<FormulaExpr>(static value => new NumberExpr(value));

        var sign = Terms.Char('-').Then(-1d)
            .Or(Terms.Char('+').Then(1d))
            .ZeroOrOne(1d);
        var signedNumber = sign.And(unsignedNumber)
            .Then(static value => value.Item1 * value.Item2);
        var commas = ZeroOrMany(Terms.Char(','));
        var vectorValues = OneOrMany(commas.SkipAnd(signedNumber)).AndSkip(commas);
        var vector = Between(Terms.Char('['), vectorValues, Terms.Char(']'))
            .Then<FormulaExpr>(static values => new VectorExpr(values));

        var arguments = Separated(Terms.Char(','), expression)
            .ZeroOrOne(Array.Empty<FormulaExpr>());
        var call = identifier
            .AndSkip(Terms.Char('('))
            .And(arguments)
            .AndSkip(Terms.Char(')'))
            .Then(static value => BuildCall(value.Item1, value.Item2));

        var parenthesized = Between(Terms.Char('('), expression, Terms.Char(')'));
        var identExpression = identifier.Then<FormulaExpr>(static name => new IdentExpr(name));
        var primary = OneOf(call, number, identExpression, parenthesized, vector);

        var powerOperator = Terms.Text(".^").Or(Terms.Text("^"));
        // An optional suffix parses each operand once. "a op b, or else a" would parse `a` twice,
        // which doubles the work at every level of brackets.
        var power = primary
            .And(powerOperator.And(unary).ZeroOrOne())
            .Then(static value => WithSuffix(value.Item1, value.Item2));

        var unaryOperator = Terms.Char('+').Then("+").Or(Terms.Char('-').Then("-"));
        unary.Parser = unaryOperator
            .And(unary)
            .Then<FormulaExpr>(static value => new UnaryExpr(value.Item1, value.Item2))
            .Or(power);

        var multiply = unary.LeftAssociative(
            (Terms.Text(".*"), static (left, right) => new BinaryExpr(".*", left, right)),
            (Terms.Text("./"), static (left, right) => new BinaryExpr("./", left, right)),
            (Terms.Text("*"), static (left, right) => new BinaryExpr("*", left, right)),
            (Terms.Text("/"), static (left, right) => new BinaryExpr("/", left, right)));
        var add = multiply.LeftAssociative(
            (Terms.Text("+"), static (left, right) => new BinaryExpr("+", left, right)),
            (Terms.Text("-"), static (left, right) => new BinaryExpr("-", left, right)));

        // One comparison only: `1 < x < 3` is refused rather than read as `(1 < x) < 3`.
        var comparisonOperator = OneOf(Terms.Text("<="), Terms.Text(">="), Terms.Text("=="), Terms.Text("!="), Terms.Text("<"), Terms.Text(">"));
        var comparison = add
            .And(comparisonOperator.And(add).ZeroOrOne())
            .Then(static value => WithSuffix(value.Item1, value.Item2));
        var both = comparison.LeftAssociative(
            (Terms.Text("&&"), static (left, right) => new BinaryExpr("&&", left, right)));
        var either = both.LeftAssociative(
            (Terms.Text("||"), static (left, right) => new BinaryExpr("||", left, right)));

        expression.Parser = either;
        return either.Eof();
    }

    private static FormulaExpr WithSuffix(FormulaExpr left, (string? Operator, FormulaExpr Right) suffix)
        => suffix.Operator is null ? left : new BinaryExpr(suffix.Operator, left, suffix.Right);

    private static FormulaExpr BuildCall(string name, IReadOnlyList<FormulaExpr> args)
    {
        if (!FormulaFunctions.TryGet(name, out _))
        {
            throw Fail($"unknown function '{name}'");
        }

        return name is "filter" or "filtfilt" ? BuildFilterCall(name, args) : new CallExpr(name, args);
    }

    private static FilterCallExpr BuildFilterCall(string method, IReadOnlyList<FormulaExpr> args)
    {
        if (args.Count != 3)
        {
            throw Fail($"{method}(b, a, channel) requires 3 arguments");
        }

        var b = VectorValues(args[0], "numerator");
        var a = VectorValues(args[1], "denominator");
        if (args[2] is not IdentExpr ident)
        {
            throw Fail($"{method} channel must be an identifier");
        }

        return new FilterCallExpr(b, a, ident.Name, method);
    }

    private static IReadOnlyList<double> VectorValues(FormulaExpr expr, string name)
        => expr switch
        {
            VectorExpr vector => vector.Values,
            NumberExpr number => [number.Value],
            _ => throw Fail($"{name} must be a numeric vector"),
        };

    private static FormulaException Fail(string message) => new(FormulaStage.Parse, message);
}
