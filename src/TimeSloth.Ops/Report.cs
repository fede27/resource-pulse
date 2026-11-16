namespace TimeSloth.Ops;

/// <summary>
/// The outcome of a check run, printed line by line. Any <see cref="Fail"/> makes the
/// command exit non-zero, which is what stops the deploy script.
/// </summary>
public sealed class Report
{
    public bool Failed { get; private set; }

    public static void Section(string title) => Console.WriteLine($"{Environment.NewLine}== {title}");

    public void Ok(string message) => Write("OK  ", message, ConsoleColor.Green);

    public void Info(string message) => Write("INFO", message, ConsoleColor.Gray);

    public void Warn(string message) => Write("WARN", message, ConsoleColor.Yellow);

    public void Fail(string message)
    {
        Failed = true;
        Write("FAIL", message, ConsoleColor.Red);
    }

    /// <summary>Ok when the condition holds, otherwise Fail.</summary>
    public void Check(bool condition, string ok, string fail)
    {
        if (condition) Ok(ok);
        else Fail(fail);
    }

    public int ExitCode => Failed ? 1 : 0;

    private static void Write(string tag, string message, ConsoleColor color)
    {
        var previous = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.Write($"  {tag} ");
        Console.ForegroundColor = previous;
        Console.WriteLine(message);
    }
}
