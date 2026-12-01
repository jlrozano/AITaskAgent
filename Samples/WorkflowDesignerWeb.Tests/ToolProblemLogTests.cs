using Microsoft.Extensions.Logging;
using WorkflowDesignerWeb.Api;

namespace WorkflowDesignerWeb.Tests;

/// <summary>The tool listing runs for every package and validation: its problems are written once per process, not once per call.</summary>
public sealed class ToolProblemLogTests
{
    private sealed class Capture : ILogger
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void A_problem_is_a_warning_once_and_debug_after_and_an_informative_one_is_information()
    {
        var unique = Guid.NewGuid().ToString("N");
        var clash = $"Tool 'view_file-{unique}' of Mcp:x has the same name as one of Plugin:A; the one of Plugin:A is used.";
        var informative = $"Tool 'view_file-{unique}' of FileTools has the same name as one of Plugin:A: the plugin's is listed and used (informative, not an error).";
        var logger = new Capture();

        // Fourteen listings, each with the same two problems.
        for (var i = 0; i < 14; i++)
        {
            ToolProblemLog.Write(logger, [clash, informative]);
        }

        Assert.Equal(1, logger.Lines.Count(l => l.Level == LogLevel.Warning));
        Assert.Equal(1, logger.Lines.Count(l => l.Level == LogLevel.Information));
        Assert.Equal(26, logger.Lines.Count(l => l.Level == LogLevel.Debug));
        Assert.Contains(clash, logger.Lines.Single(l => l.Level == LogLevel.Warning).Text);
    }
}
