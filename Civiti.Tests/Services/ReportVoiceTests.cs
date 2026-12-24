using Civiti.Infrastructure.Services.Claude;
using FluentAssertions;
using Xunit;

namespace Civiti.Tests.Services;

public class ReportVoiceTests
{
    [Fact]
    public void EveryPromptThatWritesAReport_HasTheSameVoice()
    {
        PhotoDraftPrompt.SystemPrompt.Should().Contain(ReportVoice.Rules).And.Contain(ReportVoice.Examples);
        ClaudeEnhancementService.SystemPrompt.Should().Contain(ReportVoice.Rules);
    }

    [Fact]
    public void Prompts_UseCommaBelowLetters() =>
        ClaudeEnhancementService.SystemPrompt.Should().NotContainAny("ş", "ţ", "Ş", "Ţ");

    // The parser empties a field that breaks these rules, and an example is what the model imitates.
    [Fact]
    public void Examples_FollowTheRulesForDraftText() =>
        PhotoDraftTextRules.IsAllowed(ReportVoice.Examples).Should().BeTrue();
}
