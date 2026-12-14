using System.Text;

namespace Madorin.AI.Runtime.Cli.CommandLine;

internal static class HelpRenderer
{
    private const string ExecutableName = "madorin-cli";

    public static void Render(Command command, IReadOnlyList<Command> path, TextWriter writer)
    {
        var builder = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(command.Description))
        {
            builder.AppendLine("Description:");
            builder.Append("  ").AppendLine(command.Description);
            builder.AppendLine();
        }

        builder.AppendLine("Usage:");
        builder.Append("  ").AppendLine(BuildUsage(path));
        builder.AppendLine();

        if (command.Arguments.Count > 0)
        {
            builder.AppendLine("Arguments:");
            var maxArgumentWidth = 0;
            foreach (var argument in command.Arguments)
            {
                maxArgumentWidth = Math.Max(maxArgumentWidth, argument.Name.Length + 2);
            }

            foreach (var argument in command.Arguments)
            {
                var label = $"<{argument.Name}>";
                if (string.IsNullOrWhiteSpace(argument.Description))
                {
                    builder.Append("  ").AppendLine(label);
                }
                else
                {
                    builder.Append("  ")
                        .Append(label.PadRight(maxArgumentWidth))
                        .Append("  ")
                        .AppendLine(argument.Description);
                }
            }

            builder.AppendLine();
        }

        var options = CollectOptions(command, path);
        if (options.Count > 0)
        {
            builder.AppendLine("Options:");
            var maxSignatureWidth = 0;
            foreach (var option in options)
            {
                maxSignatureWidth = Math.Max(maxSignatureWidth, option.Signature.Length);
            }

            foreach (var option in options)
            {
                builder.Append("  ")
                    .Append(option.Signature.PadRight(maxSignatureWidth))
                    .Append("  ")
                    .AppendLine(option.Description);
            }

            builder.AppendLine();
        }

        if (command.Subcommands.Count > 0)
        {
            builder.AppendLine("Commands:");
            var maxNameWidth = 0;
            foreach (var subcommand in command.Subcommands)
            {
                maxNameWidth = Math.Max(maxNameWidth, BuildCommandLabel(subcommand).Length);
            }

            foreach (var subcommand in command.Subcommands)
            {
                builder.Append("  ")
                    .Append(BuildCommandLabel(subcommand).PadRight(maxNameWidth))
                    .Append("  ")
                    .AppendLine(subcommand.Description);
            }

            builder.AppendLine();
        }

        writer.Write(builder.ToString());
    }

    private static string BuildUsage(IReadOnlyList<Command> path)
    {
        var command = path[^1];
        var names = path
            .Where(static item => !string.IsNullOrEmpty(item.Name))
            .Select(static item => item.Name);
        var commandPath = string.Join(' ', names);

        var builder = new StringBuilder(ExecutableName);
        if (commandPath.Length > 0)
        {
            builder.Append(' ').Append(commandPath);
        }

        if (command.Subcommands.Count > 0)
        {
            builder.Append(" [command]");
        }

        foreach (var argument in command.Arguments)
        {
            builder.Append(' ');
            if (argument.Arity.MinimumNumberOfValues == 0)
            {
                builder.Append("[<").Append(argument.Name).Append(">]");
            }
            else
            {
                builder.Append('<').Append(argument.Name).Append('>');
            }
        }

        builder.Append(" [options]");
        return builder.ToString();
    }

    private static List<(string Signature, string Description)> CollectOptions(
        Command command,
        IReadOnlyList<Command> path)
    {
        var options = new List<(string Signature, string Description)>();
        foreach (var option in command.Options)
        {
            options.Add((BuildSignature(option), option.Description ?? string.Empty));
        }

        options.Add(("-?, -h, --help", "Show help and usage information"));

        for (var i = 0; i < path.Count - 1; i++)
        {
            foreach (var option in path[i].Options)
            {
                if (option.Recursive)
                {
                    options.Add((BuildSignature(option), option.Description ?? string.Empty));
                }
            }
        }

        if (path.Count == 1)
        {
            options.Add(("--version", "Show version information"));
        }

        return options;
    }

    private static string BuildCommandLabel(Command command)
    {
        if (command.Arguments.Count == 0)
        {
            return command.Name;
        }

        var builder = new StringBuilder(command.Name);
        foreach (var argument in command.Arguments)
        {
            builder.Append(" <").Append(argument.Name).Append('>');
        }

        return builder.ToString();
    }

    private static string BuildSignature(Option option)
    {
        if (option.Kind == OptionValueKind.Bool)
        {
            return option.Name;
        }

        return $"{option.Name} <{option.Name[2..]}>";
    }
}
