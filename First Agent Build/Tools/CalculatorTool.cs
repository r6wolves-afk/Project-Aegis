using System.Globalization;
using System.Text.Json;

namespace First_Agent_Build.Tools;

// Calculate using only the four explicitly supported arithmetic operations.
public sealed class CalculatorTool : IAgentTool
{
    public string Name => "calculate";
    public string Description => "Perform addition, subtraction, multiplication, or division on two numbers.";

    public object Parameters { get; } = new
    {
        type = "object",
        properties = new
        {
            a = new { type = "number", description = "The first number." },
            operation = new
            {
                type = "string",
                description = "The operation to perform.",
                @enum = new[] { "add", "subtract", "multiply", "divide" }
            },
            b = new { type = "number", description = "The second number." }
        },
        required = new[] { "a", "operation", "b" }
    };

    public string Execute(JsonElement arguments)
    {
        // Validate the model-provided JSON before using any of its values.
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("a", out var aElement)
            || !aElement.TryGetDouble(out var a)
            || !double.IsFinite(a)
            || !arguments.TryGetProperty("b", out var bElement)
            || !bElement.TryGetDouble(out var b)
            || !double.IsFinite(b)
            || !arguments.TryGetProperty("operation", out var operationElement)
            || operationElement.ValueKind != JsonValueKind.String)
        {
            return "Error: provide finite numbers 'a' and 'b', plus a supported 'operation'.";
        }

        var operation = operationElement.GetString();
        double result;
        switch (operation)
        {
            case "add":
                result = a + b;
                break;
            case "subtract":
                result = a - b;
                break;
            case "multiply":
                result = a * b;
                break;
            case "divide" when b != 0:
                result = a / b;
                break;
            case "divide":
                return "Error: division by zero is not allowed.";
            default:
                return "Error: operation must be add, subtract, multiply, or divide.";
        }

        if (!double.IsFinite(result))
        {
            return "Error: the result is outside the supported numeric range.";
        }

        return string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} = {3:G}", a, operation, b, result);
    }
}
