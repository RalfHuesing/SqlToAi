using System.CommandLine;
using System.Text.Json;
using SqlToAi.Mcp;

namespace SqlToAi.Cli;

internal static class ToolCommandFactory
{
    internal static Command BuildQueryCommand(
        IReadOnlyList<ToolDefinition> tools,
        Func<string, Dictionary<string, object?>, CancellationToken, Task<int>> execute)
    {
        var query = new Command("query", "Invokes a single MCP tool directly from the command line, bypassing the MCP protocol.");

        foreach (ToolDefinition tool in tools)
        {
            query.Add(BuildToolCommand(tool, execute));
        }

        return query;
    }

    private static Command BuildToolCommand(
        ToolDefinition tool,
        Func<string, Dictionary<string, object?>, CancellationToken, Task<int>> execute)
    {
        var command = new Command(tool.Name, tool.Description);
        var valueReaders = new List<(string ArgKey, Func<ParseResult, object?> Read)>();

        foreach (KeyValuePair<string, ToolParameterDefinition> property in tool.InputSchema.Properties)
        {
            bool required = tool.InputSchema.Required.Contains(property.Key);
            valueReaders.Add(AddOption(command, property.Key, property.Value, required));
        }

        Func<ParseResult, CancellationToken, Task<int>> action = async (parseResult, cancellationToken) =>
        {
            var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach ((string argKey, Func<ParseResult, object?> read) in valueReaders)
            {
                object? value = read(parseResult);
                if (value != null)
                {
                    arguments[argKey] = value;
                }
            }

            return await execute(tool.Name, arguments, cancellationToken);
        };
        command.SetAction(action);

        return command;
    }

    private static (string ArgKey, Func<ParseResult, object?> Read) AddOption(
        Command command,
        string argKey,
        ToolParameterDefinition parameterDefinition,
        bool required)
    {
        string optionName = "--" + argKey;

        if (parameterDefinition.Type == "array" || parameterDefinition.AnyOf?.Any(shape => shape.Type == "array") == true)
        {
            var option = new Option<JsonElement?>(optionName)
            {
                Description = parameterDefinition.Description + " Supply one JSON array token, e.g. '[\"dbo.Orders\",null]'.",
                Required = required,
                Arity = ArgumentArity.ExactlyOne,
                CustomParser = result =>
                {
                    if (result.Tokens.Count != 1)
                    {
                        result.AddError("Expected one JSON array token or null.");
                        return null;
                    }
                    try
                    {
                        using var document = JsonDocument.Parse(result.Tokens.Single().Value);
                        if (document.RootElement.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                        {
                            result.AddError("Expected a JSON array or null.");
                            return null;
                        }
                        return document.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        result.AddError("Expected a valid JSON array or null.");
                        return null;
                    }
                }
            };
            command.Add(option);
            return (argKey, parseResult => parseResult.GetValue(option));
        }

        if (string.Equals(parameterDefinition.Type, "boolean", StringComparison.OrdinalIgnoreCase))
        {
            var option = new Option<bool?>(optionName)
            {
                Description = parameterDefinition.Description,
                Required = required
            };
            command.Add(option);
            return (argKey, parseResult => parseResult.GetValue(option));
        }

        if (string.Equals(parameterDefinition.Type, "integer", StringComparison.OrdinalIgnoreCase))
        {
            var option = new Option<int?>(optionName)
            {
                Description = parameterDefinition.Description,
                Required = required
            };
            command.Add(option);
            return (argKey, parseResult => parseResult.GetValue(option));
        }

        var stringOption = new Option<string>(optionName)
        {
            Description = parameterDefinition.Description,
            Required = required
        };
        command.Add(stringOption);
        return (argKey, parseResult => parseResult.GetValue(stringOption));
    }
}
