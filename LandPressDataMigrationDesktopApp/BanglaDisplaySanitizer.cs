using System;
using System.Text;
using System.Text.RegularExpressions;

namespace LandPressDataMigrationDesktopApp
{
    /// <summary>
    /// Display-only Unicode Bengali text sanitizer for Admin Fixed Preview.
    /// Repairs broken combining sequences (duplicate/conflicting matras, duplicate hasanta,
    /// misplaced nukta, orphaned combining marks, and excess whitespace) without altering
    /// database records or the migration conversion pipeline.
    /// </summary>
    public static class BanglaDisplaySanitizer
    {
        // Bengali dependent vowel signs (matras) + au length mark
        private const string MatraClass = "\u09BE-\u09C4\u09C7-\u09C8\u09CB-\u09CC\u09D7";

        // Modifiers: Chandrabindu (ঁ), Anusvara (ং), Visarga (ঃ)
        private const string ModifierClass = "\u0981-\u0983";

        // All Bengali combining marks (nukta, matras, hasanta, modifiers)
        private const string AllCombiningClass = "\u09BC\u09BE-\u09C4\u09C7-\u09C8\u09CB-\u09CD\u09D7\u0981-\u0983";

        // Valid Bengali base letters (independent vowels, consonants, khanda ta, nukta letters, Assamese ra/wa)
        private const string BaseLetterClass = "\u0985-\u0994\u0995-\u09B9\u09CE\u09DC-\u09DF\u09F0-\u09F1";

        private static readonly Regex StrayInvisibleRegex =
            new(@"[\u200B\uFEFF\u00AD]+", RegexOptions.Compiled);

        private static readonly Regex StrayJoinerNextToSpaceRegex =
            new(@"(?<=^|\s)[\u200C\u200D]+|[\u200C\u200D]+(?=\s|$)", RegexOptions.Compiled);

        // Move nukta (\u09BC) before any matras if it was typed after a matra
        private static readonly Regex MisplacedNuktaRegex =
            new($@"([{MatraClass}]+)\u09BC", RegexOptions.Compiled);

        // Collapse duplicate nuktas
        private static readonly Regex DuplicateNuktaRegex =
            new(@"\u09BC{2,}", RegexOptions.Compiled);

        // Collapse duplicate hasantas
        private static readonly Regex DuplicateHasantaRegex =
            new(@"\u09CD{2,}", RegexOptions.Compiled);

        // Remove hasanta immediately before a matra or modifier (invalid in Bengali shaping)
        private static readonly Regex HasantaBeforeMatraOrModifierRegex =
            new($@"\u09CD+(?=[{MatraClass}{ModifierClass}])", RegexOptions.Compiled);

        // Collapse runs of identical matras (e.g., ুুু -> ু, ৃৃ -> ৃ, াা -> া)
        private static readonly Regex DuplicateIdenticalMatraRegex =
            new($@"([{MatraClass}])\1+", RegexOptions.Compiled);

        // Collapse any remaining multiple matras in the same syllable to the first matra (e.g., খুূ -> খু)
        private static readonly Regex MultipleMatrasRegex =
            new($@"([{MatraClass}])[{MatraClass}]+", RegexOptions.Compiled);

        // Collapse consecutive identical modifiers (ঁ, ং, ঃ)
        private static readonly Regex DuplicateModifierRegex =
            new($@"([{ModifierClass}])\1+", RegexOptions.Compiled);

        // Remove orphaned combining marks that are not preceded by a valid Bengali base letter
        // (and not a valid ZWJ/ZWNJ continuation after a base letter)
        private static readonly Regex OrphanedCombiningRegex =
            new($@"(?<![{BaseLetterClass}{AllCombiningClass}\u200C\u200D])[{AllCombiningClass}]+", RegexOptions.Compiled);

        // Collapse multiple horizontal spaces/tabs into a single space
        private static readonly Regex MultiSpaceRegex =
            new(@"[ \t]{2,}", RegexOptions.Compiled);

        /// <summary>
        /// Cleans broken Bengali Unicode sequences for clean DirectWrite/WPF rendering.
        /// Safe to call on mixed Bangla/English/numeric strings.
        /// </summary>
        public static string FixForPreview(string? input)
        {
            if (string.IsNullOrEmpty(input))
                return input ?? string.Empty;

            string text = StrayInvisibleRegex.Replace(input, string.Empty);
            text = StrayJoinerNextToSpaceRegex.Replace(text, string.Empty);

            // Reorder nukta before matras and collapse duplicate nuktas before NFC composition
            text = MisplacedNuktaRegex.Replace(text, "\u09BC$1");
            text = DuplicateNuktaRegex.Replace(text, "\u09BC");

            // Normalize to FormC (composes ড+় -> ড়, ঢ+় -> ঢ়, য+় -> য়, ে+া -> ো, ে+ৗ -> ৌ)
            text = text.Normalize(NormalizationForm.FormC);

            // Clean hasanta sequences
            text = DuplicateHasantaRegex.Replace(text, "\u09CD");
            text = HasantaBeforeMatraOrModifierRegex.Replace(text, string.Empty);

            // Deduplicate identical matras first, then compose any remaining two-part vowels (ে+া -> ো, ে+ৗ -> ৌ)
            text = DuplicateIdenticalMatraRegex.Replace(text, "$1");
            text = text.Replace("\u09C7\u09BE", "\u09CB")
                       .Replace("\u09C7\u09D7", "\u09CC");

            // Enforce at most one matra per syllable (fixes conflicting matras like ু+ূ or ি+ী)
            text = MultipleMatrasRegex.Replace(text, "$1");

            // Deduplicate modifiers and remove any orphaned combining marks
            text = DuplicateModifierRegex.Replace(text, "$1");
            text = OrphanedCombiningRegex.Replace(text, string.Empty);

            // Final NFC pass and whitespace normalization
            text = text.Normalize(NormalizationForm.FormC);
            text = MultiSpaceRegex.Replace(text, " ").Trim();

            return text;
        }
    }
}
