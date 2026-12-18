namespace Didyma.Core.Assistant.Gemini;

/// <summary>
/// Tells where the user's utterances begin in a voice session where Gemini detects the turns: the first words
/// transcribed after the model's previous answer ended or was interrupted. Each utterance is one user turn, however
/// many transcript pieces it arrives in; silence is none. Not thread-safe: used on one thread.
/// </summary>
public sealed class UtteranceTracker
{
    private bool _waiting = true;

    /// <summary>A piece of the user's transcript arrived; true when it starts a new utterance.</summary>
    public bool Heard(string? text)
    {
        if (!_waiting || string.IsNullOrWhiteSpace(text)) return false;
        _waiting = false;
        return true;
    }

    /// <summary>The model's answer ended or was interrupted: the next words start a new utterance.</summary>
    public void AnswerEnded() => _waiting = true;
}
