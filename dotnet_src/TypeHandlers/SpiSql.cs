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
    // SQL rewriting depends only on the original text and the ordered
    // parameter names. Resolve OIDs, values and null flags on every execution.
    internal sealed class Rewrite
    {
        private readonly string original;
        private readonly string[] names;
        internal string[] Statements { get; }

        internal Rewrite(string sql, NpgsqlParameterCollection parameters, string[] statements)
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

    public static IEnumerable<string> Statements(string sql, NpgsqlParameterCollection parameters)
    {
        var text = new StringBuilder(sql.Length);
        int start = 0;
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == ';')
            {
                text.Append(sql, start, i - start);
                string statement = text.ToString();
                if (!string.IsNullOrWhiteSpace(statement))
                {
                    yield return statement;
                }

                text.Clear();
                start = i + 1;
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
                if (ordinal >= 0)
                {
                    text.Append(sql, start, i - start).Append('$').Append(ordinal + 1);
                    start = end;
                }

                i = end - 1;
            }
        }

        text.Append(sql, start, sql.Length - start);
        string tail = text.ToString();
        if (!string.IsNullOrWhiteSpace(tail))
        {
            yield return tail;
        }
    }

    private static bool IsName(char c) => c == '_' || char.IsLetterOrDigit(c);
}
