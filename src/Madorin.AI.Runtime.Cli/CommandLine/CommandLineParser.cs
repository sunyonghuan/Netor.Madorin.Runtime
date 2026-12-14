using System.Globalization;

namespace Madorin.AI.Runtime.Cli.CommandLine;

internal static class CommandLineParser
{
    public static ParseResult Parse(Command root, string[] args)
    {
        var errors = new List<ParseError>();
        var rawValues = new Dictionary<Option, List<string>>();
        var positionals = new List<string>();
        var matched = root;
        var path = new List<Command> { root };
        var requestedHelp = false;

        var index = 0;
        while (index < args.Length)
        {
            var token = args[index];
            if (token == "--")
            {
                for (var i = index + 1; i < args.Length; i++)
                {
                    positionals.Add(args[i]);
                }

                break;
            }

            if (token is "--help" or "-h" or "-?")
            {
                requestedHelp = true;
                index++;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                index = ParseOption(token, args, index, matched, path, rawValues, errors);
                continue;
            }

            var subcommand = FindSubcommand(matched, token);
            if (subcommand is not null)
            {
                matched = subcommand;
                path.Add(subcommand);
                index++;
                continue;
            }

            positionals.Add(token);
            index++;
        }

        var optionValues = ConvertOptions(rawValues, errors);
        var argumentValues = ConvertArguments(matched.Arguments, positionals, errors);
        return new ParseResult(matched, optionValues, argumentValues, errors, path, requestedHelp);
    }

    private static int ParseOption(
        string token,
        string[] args,
        int index,
        Command matched,
        List<Command> path,
        Dictionary<Option, List<string>> rawValues,
        List<ParseError> errors)
    {
        var equalsIndex = token.IndexOf('=');
        var name = equalsIndex >= 0 ? token[..equalsIndex] : token;
        var inlineValue = equalsIndex >= 0 ? token[(equalsIndex + 1)..] : null;

        var option = FindOption(matched, path, name);
        if (option is null)
        {
            errors.Add(new ParseError($"Unrecognized option '{name}'."));
            return index + 1;
        }

        if (!rawValues.TryGetValue(option, out var values))
        {
            values = [];
            rawValues[option] = values;
        }

        switch (option.Kind)
        {
            case OptionValueKind.Bool:
            {
                if (inlineValue is not null)
                {
                    values.Add(bool.TryParse(inlineValue, out var flag) ? flag.ToString() : "true");
                }
                else if (index + 1 < args.Length && IsBoolean(args[index + 1]))
                {
                    values.Add(args[index + 1]);
                    index++;
                }
                else
                {
                    values.Add(bool.TrueString);
                }

                return index + 1;
            }

            case OptionValueKind.StringArray:
            {
                if (inlineValue is not null)
                {
                    values.Add(inlineValue);
                    return index + 1;
                }

                var consumed = 0;
                while (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    values.Add(args[index + 1]);
                    index++;
                    consumed++;
                }

                if (consumed == 0)
                {
                    errors.Add(new ParseError($"Required argument missing for option: '{name}'."));
                }

                return index + 1;
            }

            case OptionValueKind.String:
            {
                var value = inlineValue;
                if (value is null)
                {
                    if (index + 1 < args.Length)
                    {
                        value = args[index + 1];
                        index++;
                    }
                    else
                    {
                        errors.Add(new ParseError($"Required argument missing for option: '{name}'."));
                    }
                }

                if (value is not null)
                {
                    values.Add(value);
                }

                return index + 1;
            }

            case OptionValueKind.Int:
            {
                var value = inlineValue;
                if (value is null)
                {
                    if (index + 1 < args.Length)
                    {
                        value = args[index + 1];
                        index++;
                    }
                    else
                    {
                        errors.Add(new ParseError($"Required argument missing for option: '{name}'."));
                        return index + 1;
                    }
                }

                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    values.Add(parsed.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    errors.Add(new ParseError($"Cannot parse argument '{value}' for option '{name}'."));
                }

                return index + 1;
            }

            case OptionValueKind.Float:
            {
                var value = inlineValue;
                if (value is null)
                {
                    if (index + 1 < args.Length)
                    {
                        value = args[index + 1];
                        index++;
                    }
                    else
                    {
                        errors.Add(new ParseError($"Required argument missing for option: '{name}'."));
                        return index + 1;
                    }
                }

                if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    values.Add(parsed.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    errors.Add(new ParseError($"Cannot parse argument '{value}' for option '{name}'."));
                }

                return index + 1;
            }

            default:
                return index + 1;
        }
    }

    private static Dictionary<Option, object?> ConvertOptions(
        Dictionary<Option, List<string>> rawValues,
        List<ParseError> errors)
    {
        var result = new Dictionary<Option, object?>();
        foreach (var pair in rawValues)
        {
            var option = pair.Key;
            var values = pair.Value;
            if (values.Count == 0)
            {
                continue;
            }

            switch (option.Kind)
            {
                case OptionValueKind.Bool:
                    result[option] = !string.Equals(values[^1], bool.FalseString, StringComparison.OrdinalIgnoreCase);
                    break;
                case OptionValueKind.String:
                    result[option] = values[^1];
                    break;
                case OptionValueKind.StringArray:
                    result[option] = values.ToArray();
                    break;
                case OptionValueKind.Int:
                    if (int.TryParse(values[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
                    {
                        result[option] = intValue;
                    }
                    else
                    {
                        errors.Add(new ParseError($"Cannot parse argument '{values[^1]}' for option '{option.Name}'."));
                    }

                    break;
                case OptionValueKind.Float:
                    if (float.TryParse(values[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var floatValue))
                    {
                        result[option] = floatValue;
                    }
                    else
                    {
                        errors.Add(new ParseError($"Cannot parse argument '{values[^1]}' for option '{option.Name}'."));
                    }

                    break;
            }
        }

        return result;
    }

    private static Dictionary<Argument, object?> ConvertArguments(
        List<Argument> arguments,
        List<string> positionals,
        List<ParseError> errors)
    {
        var result = new Dictionary<Argument, object?>();
        for (var i = 0; i < arguments.Count; i++)
        {
            var value = i < positionals.Count ? positionals[i] : null;
            if (value is not null)
            {
                result[arguments[i]] = value;
            }
        }

        if (positionals.Count > arguments.Count)
        {
            errors.Add(new ParseError($"Unrecognized command or argument '{positionals[arguments.Count]}'."));
        }

        return result;
    }

    private static Command? FindSubcommand(Command command, string name)
    {
        foreach (var subcommand in command.Subcommands)
        {
            if (string.Equals(subcommand.Name, name, StringComparison.Ordinal))
            {
                return subcommand;
            }
        }

        return null;
    }

    private static Option? FindOption(Command matched, List<Command> path, string name)
    {
        foreach (var option in matched.Options)
        {
            if (string.Equals(option.Name, name, StringComparison.Ordinal))
            {
                return option;
            }
        }

        for (var i = path.Count - 1; i >= 0; i--)
        {
            foreach (var option in path[i].Options)
            {
                if (option.Recursive && string.Equals(option.Name, name, StringComparison.Ordinal))
                {
                    return option;
                }
            }
        }

        return null;
    }

    private static bool IsBoolean(string value) =>
        string.Equals(value, bool.TrueString, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, bool.FalseString, StringComparison.OrdinalIgnoreCase);
}
