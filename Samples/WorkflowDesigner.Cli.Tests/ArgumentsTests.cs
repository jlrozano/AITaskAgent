namespace WorkflowDesigner.Cli.Tests;

public sealed class ArgumentsTests
{
    private static readonly OptionSpec[] Specs = [new("workspace", true), new("json", false), new("input-json", true)];

    [Fact]
    public void Positionals_and_options_in_any_order()
    {
        var parsed = CliArguments.Parse(["a.yaml", "--workspace", "ws", "--json", "b"], Specs);
        Assert.Equal(["a.yaml", "b"], parsed.Positionals);
        Assert.Equal("ws", parsed.Get("workspace"));
        Assert.True(parsed.Has("json"));
        Assert.Null(parsed.Get("json"));
        Assert.False(parsed.Has("input-json"));
    }

    [Fact]
    public void A_repeatable_option_collects_every_value_in_order_and_the_others_still_refuse_repeats()
    {
        OptionSpec[] specs = [new("param", true, Repeatable: true), new("workspace", true)];

        var parsed = CliArguments.Parse(["--param", "a=1", "--param=b=2", "x", "--param", "c=3"], specs);
        Assert.Equal(["a=1", "b=2", "c=3"], parsed.GetAll("param"));
        Assert.Equal("c=3", parsed.Get("param"));
        Assert.Equal(["x"], parsed.Positionals);
        Assert.Empty(parsed.GetAll("workspace"));

        var ex = Assert.Throws<UsageException>(() => CliArguments.Parse(["--workspace", "a", "--workspace", "b"], specs));
        Assert.Contains("more than once", ex.Message);
    }

    [Fact]
    public void Equals_form_is_accepted_and_keeps_later_equals_signs()
    {
        var parsed = CliArguments.Parse(["--input-json={\"a\":\"b=c\"}"], Specs);
        Assert.Equal("{\"a\":\"b=c\"}", parsed.Get("input-json"));
    }

    [Fact]
    public void A_json_value_that_starts_with_a_brace_is_a_value()
    {
        var parsed = CliArguments.Parse(["--input-json", "{\"n\": 1}", "x.yaml"], Specs);
        Assert.Equal("{\"n\": 1}", parsed.Get("input-json"));
        Assert.Equal(["x.yaml"], parsed.Positionals);
    }

    [Theory]
    [InlineData("--workspace")]
    public void A_value_option_without_value_is_an_error(string option)
    {
        var ex = Assert.Throws<UsageException>(() => CliArguments.Parse(["x.yaml", option], Specs));
        Assert.Contains("needs a value", ex.Message);
    }

    [Fact]
    public void A_value_option_followed_by_another_option_is_an_error_not_a_swallowed_flag()
    {
        var ex = Assert.Throws<UsageException>(() => CliArguments.Parse(["--workspace", "--json"], Specs));
        Assert.Contains("--workspace", ex.Message);
    }

    [Theory]
    [InlineData("--nope")]
    [InlineData("-x")]
    public void Unknown_options_are_errors(string option)
    {
        Assert.Throws<UsageException>(() => CliArguments.Parse([option], Specs));
    }

    [Fact]
    public void Repeated_options_are_errors()
    {
        var ex = Assert.Throws<UsageException>(() => CliArguments.Parse(["--workspace", "a", "--workspace", "b"], Specs));
        Assert.Contains("more than once", ex.Message);
    }

    [Fact]
    public void A_switch_does_not_take_a_value()
    {
        Assert.Throws<UsageException>(() => CliArguments.Parse(["--json=yes"], Specs));
    }

    [Fact]
    public void Help_is_recognised_and_double_dash_ends_options()
    {
        Assert.True(CliArguments.Parse(["--help"], Specs).HelpRequested);
        Assert.True(CliArguments.Parse(["-h"], Specs).HelpRequested);

        var parsed = CliArguments.Parse(["--", "--json", "-x"], Specs);
        Assert.Equal(["--json", "-x"], parsed.Positionals);
        Assert.False(parsed.Has("json"));
    }

    [Fact]
    public async Task No_command_prints_the_overview_with_a_usage_exit_code_and_unknown_commands_fail()
    {
        var none = await CliSandbox.InvokeAsync([]);
        Assert.Equal(ExitCodes.Usage, none.ExitCode);
        Assert.Contains("Exit codes", none.Out);

        var help = await CliSandbox.InvokeAsync(["--help"]);
        Assert.Equal(ExitCodes.Success, help.ExitCode);

        var unknown = await CliSandbox.InvokeAsync(["frobnicate"]);
        Assert.Equal(ExitCodes.Usage, unknown.ExitCode);
        Assert.Contains("Unknown command 'frobnicate'", unknown.Err);
    }

    [Fact]
    public void A_one_letter_alias_takes_its_value_and_an_unknown_one_is_an_error()
    {
        var specs = new[] { new OptionSpec("out", true, 'o'), new OptionSpec("json", false) };

        var parsed = CliArguments.Parse(["x.zip", "-o", "dir"], specs);
        Assert.Equal("dir", parsed.Get("out"));
        Assert.Equal(["x.zip"], parsed.Positionals);

        Assert.Throws<UsageException>(() => CliArguments.Parse(["-x"], specs));
        Assert.Throws<UsageException>(() => CliArguments.Parse(["-o"], specs));
        Assert.Throws<UsageException>(() => CliArguments.Parse(["-o", "a", "--out", "b"], specs));
        Assert.Throws<UsageException>(() => CliArguments.Parse(["-ox"], specs));
    }
}
