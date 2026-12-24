using System.Text;
using System.Text.RegularExpressions;

namespace DeployAgent.Core.Databases;

/// <param name="Line">The line in the script where the batch starts, counted from 1.</param>
public sealed record SqlBatch(string Text, int Line, int Count);

/// <summary>Understands .sql files the way SQL Server's own tools do.</summary>
public static partial class SqlScript
{
    [GeneratedRegex(@"^\s*GO(?:\s+(\d+))?\s*;?\s*(?:--.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Separator();

    [GeneratedRegex(@"^\s*:(?:r|setvar|connect|on\s+error|out|error|exit|quit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CommandLineDirective();

    [GeneratedRegex(@"\b(?:USE\s+(?<use>\[(?:[^\]]|\]\])+\]|[\w$#@]+)|(?<drop>DROP\s+DATABASE)|(?<create>CREATE\s+DATABASE))", RegexOptions.IgnoreCase)]
    private static partial Regex Risky();

    /// <summary>Splits a script at lines that contain only GO. GO inside comments and quoted text does not count.</summary>
    /// <exception cref="FormatException">The script uses commands that only sqlcmd understands.</exception>
    public static IReadOnlyList<SqlBatch> Split(string script)
    {
        var batches = new List<SqlBatch>();
        var current = new StringBuilder();
        var state = new Scanner();
        var number = 0;
        var start = 1;
        foreach (var line in script.ReplaceLineEndings("\n").Split('\n'))
        {
            number++;
            if (state.IsPlain)
            {
                if (CommandLineDirective().IsMatch(line))
                    throw new FormatException($"Line {number} uses a command that only the sqlcmd tool understands: {line.Trim()}");
                if (Separator().Match(line) is { Success: true } match)
                {
                    Add(match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 1);
                    start = number + 1;
                    continue;
                }
            }
            state.Read(line);
            current.Append(line).Append('\n');
        }
        Add(1);
        return batches;

        void Add(int count)
        {
            if (!string.IsNullOrWhiteSpace(current.ToString()) && count > 0)
                batches.Add(new SqlBatch(current.ToString(), start, count));
            current.Clear();
        }
    }

    /// <summary>Names statements that reach outside the chosen database.</summary>
    public static IReadOnlyList<string> FindRisks(string script, string database)
    {
        var state = new Scanner();
        var code = new StringBuilder();
        foreach (var line in script.ReplaceLineEndings("\n").Split('\n'))
            code.Append(state.Read(line)).Append('\n');

        var risks = new List<string>();
        foreach (Match match in Risky().Matches(code.ToString()))
        {
            if (match.Groups["use"] is { Success: true } use)
            {
                var name = use.Value.StartsWith('[') ? use.Value[1..^1].Replace("]]", "]") : use.Value;
                if (!name.Equals(database, StringComparison.OrdinalIgnoreCase))
                    risks.Add($"The script switches to another database: {name}.");
            }
            else
            {
                risks.Add(match.Groups["drop"].Success ? "The script deletes a database." : "The script creates a database itself.");
            }
        }
        return [.. risks.Distinct()];
    }

    /// <summary>Follows comments and quotes from line to line.</summary>
    private sealed class Scanner
    {
        private int _commentDepth;
        private char _quote;

        public bool IsPlain => _commentDepth == 0 && _quote == '\0';

        /// <summary>Reads one line and returns its code, without comments and quoted text. [Names] are kept.</summary>
        public string Read(string line)
        {
            var code = new StringBuilder();
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                var next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (_commentDepth > 0)
                {
                    // T-SQL block comments can contain others.
                    if (c == '/' && next == '*') { _commentDepth++; i++; }
                    else if (c == '*' && next == '/') { _commentDepth--; i++; }
                }
                else if (_quote != '\0')
                {
                    if (_quote == ']')
                        code.Append(c);
                    if (c == _quote && next == _quote)
                    {
                        // A doubled quote stands for the character itself.
                        if (_quote == ']')
                            code.Append(next);
                        i++;
                    }
                    else if (c == _quote)
                    {
                        _quote = '\0';
                    }
                }
                else if (c == '-' && next == '-')
                {
                    break;
                }
                else if (c == '/' && next == '*')
                {
                    _commentDepth++;
                    i++;
                }
                else
                {
                    _quote = c switch { '\'' => '\'', '"' => '"', '[' => ']', _ => '\0' };
                    if (_quote is '\0' or ']')
                        code.Append(c);
                }
            }
            return code.ToString();
        }
    }
}
