using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Core.Configuration;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

/// <summary>
/// <c>/model &lt;name&gt;</c> assumes the operator already knows the model id. That was fine when
/// every model was one they had written into <c>arcanum.json</c>; with a Familiar the set belongs to
/// the vendor and changes without a configuration edit, so selection has to be discoverable and
/// keyboard-operable. These facts pin the picker's behaviour: what it lists, how typing narrows
/// it, and that it agrees with <c>/model</c>.
/// </summary>
public sealed class CommandCenterModelPickerTests
{
    private static readonly ModelInfoDto[] Models =
    [
        new("gpt-4o", "compat", "OpenAICompatible", "***", 128_000),
        new("gpt-4o-mini", "compat", "OpenAICompatible", "***", 128_000),
        new("claude-sonnet", "ClaudeCode-subscription", "ClaudeCodeCli", string.Empty, 200_000),
    ];

    [Fact]
    public void Every_provider_kind_appears_in_one_list()
    {
        IReadOnlyList<ModelPickerItem> items = CommandCenterModelPicker.Build(Models);

        Assert.Equal(
            ["gpt-4o", "gpt-4o-mini", "claude-sonnet"],
            items.Select(static item => item.Model));
    }

    [Fact]
    public void Models_are_grouped_by_provider_in_configured_order()
    {
        ModelInfoDto[] interleaved =
        [
            new("gpt-4o", "compat", "OpenAICompatible", "***", 128_000),
            new("claude-sonnet", "ClaudeCode-subscription", "ClaudeCodeCli", string.Empty, 200_000),
            new("gpt-4o-mini", "compat", "OpenAICompatible", "***", 128_000),
        ];

        IReadOnlyList<ModelPickerItem> items = CommandCenterModelPicker.Build(interleaved);

        Assert.Equal(
            ["gpt-4o", "gpt-4o-mini", "claude-sonnet"],
            items.Select(static item => item.Model));
    }

    /// <summary>
    /// A request chooses a model id only; duplicate listings describe providers, not separate choices.
    /// </summary>
    [Fact]
    public void The_same_model_on_two_providers_is_offered_once_with_both_listing_names()
    {
        ModelInfoDto[] duplicated =
        [
            new("shared", "one", "OpenAICompatible", "***", 8_192),
            new("shared", "two", "OpenAICompatible", "***", 8_192),
        ];

        IReadOnlyList<ModelPickerItem> items = CommandCenterModelPicker.Build(duplicated);

        Assert.Equal("one, two", Assert.Single(items).ProviderNames);
    }

    [Fact]
    public void Rows_are_stripped_of_terminal_controls()
    {
        ModelInfoDto[] hostile = [new("ok\u001b]52;c;QUFBQQ==\u0007title\u001b[2J\u009b", "ok\u001b]52;c;QUFBQQ==\u0007title\u001b[2J\u009b", "OpenAICompatible", "***", 8_192)];

        IReadOnlyList<string> lines = CommandCenterModelPicker.Render(
            CommandCenterModelPicker.Build(hostile),
            activeModel: null);

        string text = Assert.Single(lines);

        Assert.Contains("oktitle", text, StringComparison.Ordinal);

        Assert.DoesNotContain('\u001b', text);

        Assert.DoesNotContain('\u0007', text);

        Assert.DoesNotContain('\u009b', text);
    }

    [Fact]
    public void The_active_model_is_marked()
    {
        IReadOnlyList<string> lines = CommandCenterModelPicker.Render(
            CommandCenterModelPicker.Build(Models),
            activeModel: "claude-sonnet");

        Assert.Contains(
            lines,
            static line =>
                line.StartsWith(CommandCenterModelPicker.ActiveMarker, StringComparison.Ordinal)
                && line.Contains("claude-sonnet", StringComparison.Ordinal));

        Assert.DoesNotContain(
            lines,
            static line =>
                line.StartsWith(CommandCenterModelPicker.ActiveMarker, StringComparison.Ordinal)
                && line.Contains("gpt-4o-mini", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_row_names_the_provider_the_model_comes_from()
    {
        IReadOnlyList<string> lines = CommandCenterModelPicker.Render(
            CommandCenterModelPicker.Build(Models),
            activeModel: null);

        Assert.All(lines, static line => Assert.Contains('(', line));
    }

    [Theory]
    [InlineData("mini", new[] { "gpt-4o-mini" })]
    [InlineData("MINI", new[] { "gpt-4o-mini" })]
    [InlineData("claude", new[] { "claude-sonnet" })]
    [InlineData("", new[] { "gpt-4o", "gpt-4o-mini", "claude-sonnet" })]
    public void Type_ahead_narrows_by_model_name(string filter, string[] expected)
    {
        IReadOnlyList<ModelPickerItem> filtered = CommandCenterModelPicker.Filter(
            CommandCenterModelPicker.Build(Models),
            filter);

        Assert.Equal(expected, filtered.Select(static item => item.Model));
    }

    /// <summary>
    /// An operator who knows where a model comes from but not what it is called can narrow by
    /// provider — which is the ordinary case for a subscription-backed CLI.
    /// </summary>
    [Fact]
    public void Type_ahead_also_narrows_by_provider_name()
    {
        IReadOnlyList<ModelPickerItem> filtered = CommandCenterModelPicker.Filter(
            CommandCenterModelPicker.Build(Models),
            "ClaudeCode");

        Assert.Equal(["claude-sonnet"], filtered.Select(static item => item.Model));
    }

    /// <summary>
    /// With a Familiar declaring no models the list can legitimately be empty, and the picker
    /// still has to say something useful — the free-text path is not a failure state.
    /// </summary>
    [Fact]
    public void An_empty_list_renders_a_row_pointing_at_the_slash_command()
    {
        IReadOnlyList<string> lines = CommandCenterModelPicker.Render([], activeModel: null);

        string only = Assert.Single(lines);

        Assert.Contains("/model", only, StringComparison.Ordinal);
    }
}
