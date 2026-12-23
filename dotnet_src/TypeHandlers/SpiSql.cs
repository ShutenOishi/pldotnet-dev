using System;
using System.Collections.Generic;
using System.Text;
using Npgsql;

namespace PlDotNET.Handler;

/// <summary>
/// Keep parameter values separate from SQL. PostgreSQL binds $1, $2, ...
/// directly. Translate the legacy @name syntax and preserve result boundaries
/// without rewriting quoted text, quoted identifiers or comments.
/// </summary>
internal static class SpiSql
{
    internal readonly record struct Statement(string Sql, int Offset, int Count);

    // SQL rewriting depends only on the original text and the ordered
    // parameter names. Resolve OIDs, values and null flags on every execution.
    internal sealed class Rewrite
    {
        private readonly string original;
        private readonly string[] names;
        internal Statement[] Statements { get; }

        internal Rewrite(string sql, NpgsqlParameterCollection parameters, Statement[] statements)
        {
            original = sql;
            Statements = statements;
            names = new string[parameters.Count];
            for (int i = 0; i < names.Length; ++i) names[i] = parameters[i].ParameterName;
        }

        internal bool Matches(string sql, NpgsqlParameterCollection parameters)
        {
            if (sql != original || names.Length != parameters.Count) return false;
            for (int i = 0; i < names.Length; ++i)
                if (names[i] != parameters[i].ParameterName) return false;
            return true;
        }
    }

    public static bool CanExecuteDirectly(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Contains('\0'))
        {
            throw new ArgumentException("Expected nonempty SQL without NULs.");
        }

        // PostgreSQL accepts a single terminator. Pass it through without
        // allocating a splitter, StringBuilder or trimmed SQL string.
        int marker = sql.AsSpan().IndexOfAny('@', ';');
        return marker < 0 || (sql[marker] == ';'
            && sql.AsSpan(marker + 1).IndexOfAnyExcept(" \t\r\n") < 0
            && !sql.AsSpan(0, marker).IsWhiteSpace());
    }

    public static IEnumerable<Statement> Statements(string sql, NpgsqlParameterCollection parameters, bool bounded)
    {
        var text = new StringBuilder(sql.Length);
        int start = 0;
        // EF numbers parameters across the whole batch. For a named-only
        // batch, bind just the contiguous range each statement uses. Any
        // original '$' keeps the original numbering, including mixed SQL.
        List<(int From, int To, int Ordinal)>? markers =
            bounded && parameters.Count > 1 && sql.Contains(';') && !sql.Contains('$') ? [] : null;

        Statement Finish(int end)
        {
            int offset = 0, count = parameters.Count;
            if (markers is { Count: > 0 })
            {
                offset = parameters.Count;
                int last = 0;
                foreach (var marker in markers)
                {
                    offset = Math.Min(offset, marker.Ordinal);
                    last = Math.Max(last, marker.Ordinal);
                }
                count = last - offset + 1;
                foreach (var marker in markers)
                {
                    text.Append(sql, start, marker.From - start).Append('$').Append(marker.Ordinal - offset + 1);
                    start = marker.To;
                }
                markers.Clear();
            }

            text.Append(sql, start, end - start);
            var statement = new Statement(text.ToString(), offset, count);
            text.Clear();
            start = end + 1;
            return statement;
        }

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == ';')
            {
                var statement = Finish(i);
                if (!string.IsNullOrWhiteSpace(statement.Sql))
                {
                    yield return statement;
                }
            }
            else if (c == '-' && next == '-')
            {
                int end = sql.IndexOfAny(['\r', '\n'], i + 2);
                i = end < 0 ? sql.Length : end;
            }
            else if (c == '/' && next == '*')
            {
                int depth = 1;
                i++;
                while (depth > 0 && ++i + 1 < sql.Length)
                {
                    if (sql[i] == '/' && sql[i + 1] == '*')
                    {
                        depth++;
                        i++;
                    }
                    else if (sql[i] == '*' && sql[i + 1] == '/')
                    {
                        depth--;
                        i++;
                    }
                }
            }
            else if (c is '\'' or '"')
            {
                bool escapes = c == '\'' && i > 0 && sql[i - 1] is 'e' or 'E';
                while (++i < sql.Length)
                {
                    if (escapes && sql[i] == '\\')
                    {
                        i++;
                    }
                    else if (sql[i] == c)
                    {
                        if (i + 1 == sql.Length || sql[i + 1] != c)
                        {
                            break;
                        }

                        i++;
                    }
                }
            }
            else if (c == '$' && !char.IsDigit(next) && (i == 0 || !IsName(sql[i - 1])))
            {
                int end = i + 1;
                while (end < sql.Length && IsName(sql[end]))
                {
                    end++;
                }

                if (end < sql.Length && sql[end] == '$')
                {
                    string tag = sql.Substring(i, end - i + 1);
                    int close = sql.IndexOf(tag, end + 1, StringComparison.Ordinal);
                    i = close < 0 ? sql.Length : close + tag.Length - 1;
                }
            }
            else if (c == '@' && IsName(next) && (i == 0 || sql[i - 1] != '@'))
            {
                int end = i + 1;
                while (end < sql.Length && IsName(sql[end]))
                {
                    end++;
                }

                string name = sql.Substring(i + 1, end - i - 1);
                int ordinal = parameters.IndexOf(name);
                if (ordinal >= 0 && markers != null)
                {
                    markers.Add((i, end, ordinal));
                }
                else if (ordinal >= 0)
                {
                    text.Append(sql, start, i - start).Append('$').Append(ordinal + 1);
                    start = end;
                }

                i = end - 1;
            }
        }

        var tail = Finish(sql.Length);
        if (!string.IsNullOrWhiteSpace(tail.Sql))
        {
            yield return tail;
        }
    }

    private static bool IsName(char c) => c == '_' || char.IsLetterOrDigit(c);
}
