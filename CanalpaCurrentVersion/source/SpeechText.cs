// Strips roleplay stage directions out of a reply before it reaches TTS.
//
// Models answering in character write actions inline: "*frantically mashing
// buttons* I've almost got it!". The subtitle should keep that - it is half the
// performance - but a voice reading "asterisk frantically mashing buttons
// asterisk" out loud is not what anyone wants. So the text is filtered on its
// way to the synthesiser only, and what the game draws on screen is untouched.
//
// Single and double asterisks are treated differently on purpose:
//
//   *grabs the controller*   a stage direction  -> dropped whole
//   **almost got it**        emphasis on words she actually says -> markers
//                            dropped, words kept
//
// That split matches how these models actually use the two, and getting it
// backwards would either mute spoken dialogue or read directions aloud.
using System.Text.RegularExpressions;

namespace AI2UCustomAI
{
    internal static class SpeechText
    {
        // Deliberately non-greedy: a reply with several actions in it must lose
        // each one separately, not everything between the first and last marker.
        static readonly Regex Triple = new Regex(@"\*{3}(.+?)\*{3}", RegexOptions.Singleline);
        static readonly Regex Emphasis = new Regex(@"\*\*(?!\*)(.+?)\*\*", RegexOptions.Singleline);
        // Word-boundary guards keep inline profanity ("f*ck") or math ("2*3") intact
        // while removing inline *stage directions*.
        static readonly Regex Action = new Regex(@"(?<!\w)\*(\S[^*]*?)\*(?!\w)", RegexOptions.Singleline);
        // Unclosed *action at the end of a clipped reply.
        static readonly Regex Dangling = new Regex(@"(?<!\w)\*\S[^*]*$", RegexOptions.Singleline);
        static readonly Regex Spaces = new Regex(@"\s{2,}");
        static readonly Regex SpaceBeforePunct = new Regex(@"\s+([,.!?;:])");
        // Empty quotes, standalone dots/dashes, etc. - nothing for TTS to speak.
        static readonly Regex Speakable = new Regex(@"[\p{L}\p{N}]");

        // Returns the words worth speaking, or an empty string when the reply was
        // nothing but stage directions - the caller skips synthesis entirely in
        // that case rather than paying for a clip of silence.
        public static string ForSpeech(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;

            string s = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            if (s.IndexOf('*') >= 0)
            {
                s = Triple.Replace(s, "$1");
                s = Emphasis.Replace(s, "$1");
                s = Action.Replace(s, " ");
                s = Dangling.Replace(s, " ");
            }

            s = Spaces.Replace(s, " ");
            s = SpaceBeforePunct.Replace(s, "$1");
            s = s.Trim();

            return Speakable.IsMatch(s) ? s : string.Empty;
        }
    }
}
