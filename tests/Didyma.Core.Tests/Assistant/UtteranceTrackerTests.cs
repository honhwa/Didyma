using Didyma.Core.Assistant.Gemini;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class UtteranceTrackerTests
{
    [Fact]
    public void The_first_words_start_an_utterance_and_the_rest_of_it_does_not()
    {
        var tracker = new UtteranceTracker();

        Assert.True(tracker.Heard("Show me"));
        Assert.False(tracker.Heard(" today's"));
        Assert.False(tracker.Heard(" flight legs"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void Blank_transcripts_never_start_an_utterance(string? text)
    {
        var tracker = new UtteranceTracker();

        Assert.False(tracker.Heard(text));
        Assert.True(tracker.Heard("yes"));
    }

    [Fact]
    public void Words_after_the_answer_ended_or_was_interrupted_start_the_next_utterance()
    {
        var tracker = new UtteranceTracker();
        tracker.Heard("Show me today's flight legs");

        tracker.AnswerEnded();
        tracker.AnswerEnded();
        Assert.False(tracker.Heard(" "));
        Assert.True(tracker.Heard("yes"));
        Assert.False(tracker.Heard(", run it"));

        tracker.AnswerEnded(); // interrupted
        Assert.True(tracker.Heard("wait"));
    }
}
