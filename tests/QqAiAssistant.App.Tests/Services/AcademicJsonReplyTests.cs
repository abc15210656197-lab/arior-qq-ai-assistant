using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicJsonReplyTests
{
    [Theory]
    [InlineData("  ```JSON  \r\n[]\r\n```\r\n", "[]\r\n")]
    [InlineData("```   \n{}\n  ```\t", "{}\n")]
    [InlineData("~~~~ json\r[1]\r~~~~", "[1]\r")]
    [InlineData("```json\n[{\"text\":\"```\"}]\n```", "[{\"text\":\"```\"}]\n")]
    public void PeelsOnlyTheOuterLines(string input, string expected) =>
        Assert.Equal(expected, AcademicJsonReply.Payload(input).ToString());

    [Theory]
    [InlineData("  [1]\r\n")]
    [InlineData("说明\n```json\n[]\n```")]
    [InlineData("```json\n[]\n```\n说明")]
    [InlineData("```json\n[]\n```\n```\n[]\n```")]
    [InlineData("```yaml\n[]\n```")]
    [InlineData("```json\n[]")]
    [InlineData("```json\n[]\n~~~")]
    public void LeavesPlainOrAmbiguousRepliesUntouched(string input) =>
        Assert.Equal(input, AcademicJsonReply.Payload(input).ToString());
}
