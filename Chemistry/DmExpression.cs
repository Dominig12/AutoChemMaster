using System.Text.RegularExpressions;

namespace AutoChemMaster.Chemistry;

// Only constant expressions used by the source declarations and preprocessor.
// Unsupported syntax must never turn into a plausible dose or temperature.
internal static class DmExpression
{
    private static readonly Regex Token = new(
        @"\G\s*(\d+(?:\.\d*)?(?:[eE][+-]?\d+)?|\.\d+(?:[eE][+-]?\d+)?|[A-Za-z_]\w*|\*\*|<<|>>|==|!=|>=|<=|&&|\|\||[()+*/%<>&|!-])",
        RegexOptions.Compiled);

    public static decimal? Evaluate(string? expression)
    {
        if (expression is null || expression.Length > 4096) return null;
        expression = expression.Trim();
        if (expression is "TRUE") return 1;
        if (expression is "FALSE" or "null") return 0;
        if (SourceScanner.Number(expression) is decimal literal) return literal;
        if (expression.Length == 0 || expression[0] is '"' or '\'' or '/' || expression.StartsWith("list(")) return null;

        var tokens = new List<string>();
        for (int position = 0; position < expression.Length;)
        {
            var match = Token.Match(expression, position);
            if (!match.Success || tokens.Count >= 128) return null;
            tokens.Add(match.Groups[1].Value);
            position += match.Length;
        }
        int index = 0;
        decimal Parse(int minimumPrecedence)
        {
            if (index >= tokens.Count) throw new FormatException();
            var token = tokens[index++];
            decimal value = token switch
            {
                "(" => Parse(0),
                "-" => -Parse(11),
                "+" => Parse(11),
                "!" => Bool(Parse(11) == 0),
                "TRUE" => 1,
                "FALSE" or "null" => 0,
                _ => SourceScanner.Number(token) ?? throw new FormatException()
            };
            if (token == "(" && (index >= tokens.Count || tokens[index++] != ")")) throw new FormatException();
            while (index < tokens.Count)
            {
                var op = tokens[index];
                int precedence = op switch
                {
                    "||" => 1, "&&" => 2, "|" => 3, "&" => 4,
                    "==" or "!=" => 5, ">" or "<" or ">=" or "<=" => 6,
                    "<<" or ">>" => 7, "+" or "-" => 8, "*" or "/" or "%" => 9, "**" => 10,
                    _ => -1
                };
                if (precedence < minimumPrecedence) break;
                index++;
                decimal right = Parse(op == "**" ? precedence : precedence + 1);
                value = op switch
                {
                    "||" => Bool(value != 0 || right != 0), "&&" => Bool(value != 0 && right != 0),
                    "|" => Integer(value) | Integer(right), "&" => Integer(value) & Integer(right),
                    "==" => Bool(value == right), "!=" => Bool(value != right),
                    ">" => Bool(value > right), "<" => Bool(value < right),
                    ">=" => Bool(value >= right), "<=" => Bool(value <= right),
                    "<<" when right is >= 0 and < 24 => Integer(value) << (int)Integer(right),
                    ">>" when right is >= 0 and < 24 => Integer(value) >> (int)Integer(right),
                    "+" => value + right, "-" => value - right, "*" => value * right,
                    "/" => value / right, "%" => value % right,
                    "**" => (decimal)Math.Pow((double)value, (double)right),
                    _ => throw new FormatException()
                };
            }
            return value;
        }
        try
        {
            var result = Parse(0);
            return index == tokens.Count ? result : null;
        }
        catch (Exception ex) when (ex is ArithmeticException or FormatException) { return null; }
    }

    private static decimal Bool(bool value) => value ? 1 : 0;
    private static long Integer(decimal value) => decimal.IsInteger(value) ? (long)value : throw new FormatException();
}
