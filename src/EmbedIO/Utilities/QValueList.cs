using System;
using System.Collections.Generic;

namespace EmbedIO.Utilities
{
    /// <summary>
    /// <para>Represents a list of names with associated quality values extracted from an HTTP header,
    /// e.g. <c>gzip; q=0.9, deflate</c>.</para>
    /// <para>See <see href="https://tools.ietf.org/html/rfc7231#section-5.3">RFC7231, section 5.3</see>.</para>
    /// <para>This class ignores and discards extensions (<c>accept-ext</c> in RFC7231 terminology).</para>
    /// <para>If a name has one or more parameters (e.g. <c>text/html;level=1</c>) it is not
    /// further parsed: parameters will appear as part of the name.</para>
    /// </summary>
    public sealed class QValueList
    {
        /// <summary>
        /// <para>A value signifying "anything will do" in request headers.</para>
        /// <para>For example, a request header of
        /// <c>Accept-Encoding: *;q=0.8, gzip</c> means "I prefer GZip compression;
        /// if it is not available, any other compression (including no compression at all)
        /// is OK for me".</para>
        /// </summary>
        public const string Wildcard = "*";

        /// <summary>
        /// Initializes a new instance of the <see cref="QValueList"/> class
        /// by parsing comma-separated request header values.
        /// </summary>
        /// <param name="useWildcard">If set to <see langword="true"/>, a value of <c>*</c>
        /// will be treated as signifying "anything".</param>
        /// <param name="headerValues">A list of comma-separated header values.</param>
        /// <seealso cref="UseWildcard"/>
        public QValueList(bool useWildcard, string? headerValues)
        {
            UseWildcard = useWildcard;
            QValues = Parse(headerValues);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="QValueList"/> class
        /// by parsing comma-separated request header values.
        /// </summary>
        /// <param name="useWildcard">If set to <see langword="true"/>, a value of <c>*</c>
        /// will be treated as signifying "anything".</param>
        /// <param name="headerValues">An enumeration of header values.
        /// Note that each element of the enumeration may in turn be
        /// a comma-separated list.</param>
        /// <seealso cref="UseWildcard"/>
        public QValueList(bool useWildcard, IEnumerable<string?>? headerValues)
        {
            UseWildcard = useWildcard;
            QValues = Parse(headerValues);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="QValueList"/> class
        /// by parsing comma-separated request header values.
        /// </summary>
        /// <param name="useWildcard">If set to <see langword="true"/>, a value of <c>*</c>
        /// will be treated as signifying "anything".</param>
        /// <param name="headerValues">An array of header values.
        /// Note that each element of the array may in turn be
        /// a comma-separated list.</param>
        /// <seealso cref="UseWildcard"/>
        public QValueList(bool useWildcard, params string?[]? headerValues)
            : this(useWildcard, headerValues as IEnumerable<string?>)
        { }

        /// <summary>
        /// Gets a dictionary associating values with their relative weight
        /// (an integer ranging from 0 to 1000) and their position in the
        /// list of header values from which this instance has been constructed.
        /// </summary>
        /// <remarks>
        /// <para>This property does not usually need to be used directly;
        /// use the <see cref="IsCandidate"/>, <see cref="FindPreferred"/>,
        /// <see cref="FindPreferredIndex(IEnumerable{string})"/>, and
        /// <see cref="FindPreferredIndex(string[])"/> methods instead.</para>
        /// </remarks>
        /// <seealso cref="IsCandidate"/>
        /// <seealso cref="FindPreferred"/>
        /// <seealso cref="FindPreferredIndex(IEnumerable{string})"/>
        /// <seealso cref="FindPreferredIndex(string[])"/>
        public IReadOnlyDictionary<string, (int Weight, int Ordinal)> QValues { get; }

        /// <summary>
        /// Gets a value indicating whether <c>*</c> is treated as a special value
        /// with the meaning of "anything".
        /// </summary>
        public bool UseWildcard { get; }

        /// <summary>
        /// Determines whether the specified value is a possible candidate.
        /// </summary>
        /// <param name="value">The value.</param>
        /// <returns><see langword="true"/>if <paramref name="value"/> is a candidate;
        /// otherwise, <see langword="false"/>.</returns>
        public bool IsCandidate(string value) =>
            TryGetCandidateValue(Validate.NotNull(nameof(value), value), out var candidate) && candidate.Weight > 0;

        /// <summary>
        /// Attempts to determine whether the weight of a possible candidate.
        /// </summary>
        /// <param name="value">The value whose weight is to be determined.</param>
        /// <param name="weight">When this method returns <see langword="true"/>,
        /// the weight of the candidate.</param>
        /// <returns><see langword="true"/> if <paramref name="value"/> is a candidate;
        /// otherwise, <see langword="false"/>.</returns>
        public bool TryGetWeight(string value, out int weight)
        {
            var result = TryGetCandidateValue(Validate.NotNull(nameof(value), value), out var candidate);
            weight = candidate.Weight;
            return result;
        }

        /// <summary>
        /// Finds the value preferred by the client among an enumeration of values.
        /// </summary>
        /// <param name="values">The values.</param>
        /// <returns>The value preferred by the client, or <see langword="null"/>
        /// if none of the provided <paramref name="values"/> is accepted.</returns>
        public string? FindPreferred(IEnumerable<string> values) =>
            FindPreferredCore(values, out var result) >= 0 ? result : null;

        /// <summary>
        /// Finds the index of the value preferred by the client in a list of values.
        /// </summary>
        /// <param name="values">The values.</param>
        /// <returns>The index of the value preferred by the client, or -1
        /// if none of the values in <paramref name="values"/> is accepted.</returns>
        public int FindPreferredIndex(IEnumerable<string> values) => FindPreferredCore(values, out _);

        /// <summary>
        /// Finds the index of the value preferred by the client in an array of values.
        /// </summary>
        /// <param name="values">The values.</param>
        /// <returns>The index of the value preferred by the client, or -1
        /// if none of the values in <paramref name="values"/> is accepted.</returns>
        public int FindPreferredIndex(params string[] values) => FindPreferredIndex(values as IReadOnlyList<string>);

        private static Dictionary<string, (int Weight, int Ordinal)> Parse(string? headerValues)
        {
            var result = new Dictionary<string, (int Weight, int Ordinal)>(StringComparer.OrdinalIgnoreCase);
            var ordinal = 0;
            ParseCore(headerValues, result, ref ordinal);
            return result;
        }

        private static Dictionary<string, (int Weight, int Ordinal)> Parse(IEnumerable<string?>? headerValues)
        {
            var result = new Dictionary<string, (int Weight, int Ordinal)>(StringComparer.OrdinalIgnoreCase);

            if (headerValues == null) return result;

            // Header field values form one ordered list. Equal-weight candidates must
            // keep their relative positions when a sender splits that list across fields.
            var ordinal = 0;

            // Header values usually arrive as an array; walk it without an enumerator.
            if (headerValues is string?[] array)
            {
                foreach (var headerValue in array)
                    ParseCore(headerValue, result, ref ordinal);
            }

            else
            {
                foreach (var headerValue in headerValues)
                    ParseCore(headerValue, result, ref ordinal);
            }

            return result;
        }

        private static void ParseCore(
            string? text,
            Dictionary<string, (int Weight, int Ordinal)> dictionary,
            ref int ordinal
        )
        {
            if (text == null || text.Length == 0)
                return;

            var length = text.Length;
            var position = 0;

            while (position < length)
            {
                var stop = EmbedIO.Internal.StringOperations.IndexOfOrdinal(text, ',', position);

                if (stop < 0)
                    stop = length;

                FindQuality(text, position, stop, out var nameEnd, out var weight);
                var name = text
                    .Substring(position, nameEnd - position)
                    .Trim();

                if (!string.IsNullOrEmpty(name))
                    dictionary[name] = (weight, ordinal);

                position = stop + 1;
                ordinal++;
            }
        }

        // Find the first quality field accepted by the legacy grammar.
        private static void FindQuality(string text, int start, int end, out int nameEnd, out int weight)
        {
            for (
                var separator = EmbedIO.Internal.StringOperations.IndexOfOrdinal(text, ';', start, end - start);
                separator >= 0;
                separator = EmbedIO.Internal.StringOperations.IndexOfOrdinal(
                    text,
                    ';',
                    separator + 1,
                    end - separator - 1
                )
            )
            {
                if (TryParseQuality(text, separator + 1, end, out weight))
                {
                    nameEnd = separator;
                    return;
                }
            }

            nameEnd = end;
            weight = 1000;
        }

        // One parameter after a ';': "q=" and 0 or 1 with up to three decimals, followed by
        // nothing but blanks before the next ';' or the end of the element.
        private static bool TryParseQuality(string text, int position, int end, out int weight)
        {
            weight = 1000;
            position = SkipBlanks(text, position, end);

            // RFC 9110, Section 12.4.2: the weight's name "q" is case-insensitive.
            if (position + 2 >= end || text[position] is not ('q' or 'Q') || text[position + 1] != '=')
                return false;

            position += 2;
            var one = text[position] == '1';

            if (!one && text[position] != '0')
                return false;

            position++;
            var candidate = one ? 1000 : 0;

            if (
                position < end
                && text[position] == '.'
                && !TryParseFraction(text, ref position, end, one, out candidate)
            )
                return false;

            position = SkipBlanks(text, position, end);

            // The original regex's end anchor also accepted a single final LF.
            if (position < end && text[position] != ';' && !(position == end - 1 && text[position] == '\n'))
                return false;

            weight = candidate;
            return true;
        }

        // The digits after the point, at most three: "1." allows only zeros and keeps 1000,
        // "0." scales fewer than three digits up to thousandths.
        private static bool TryParseFraction(string text, ref int position, int end, bool one, out int weight)
        {
            weight = 0;
            var digits = 0;
            position++;

            while (position < end && digits < 3 && (one ? text[position] == '0' : char.IsDigit(text[position])))
            {
                weight = 10 * weight + text[position++] - '0';
                digits++;
            }

            if (digits == 0)
                return false;

            if (one)
                weight = 1000;

            else
                while (digits++ < 3) weight *= 10;

            return true;
        }

        private static int SkipBlanks(string text, int position, int end)
        {
            while (position < end && (text[position] == ' ' || text[position] == '\t'))
                position++;

            return position;
        }

        private static int CompareQualities((int Weight, int Ordinal) a, (int Weight, int Ordinal) b)
        {
            if (a.Weight > b.Weight)
                return 1;

            if (a.Weight < b.Weight)
                return -1;

            if (a.Ordinal < b.Ordinal)
                return 1;

            if (a.Ordinal > b.Ordinal)
                return -1;

            return 0;
        }

        private int FindPreferredCore(IEnumerable<string> values, out string? result)
        {
            values = Validate.NotNull(nameof(values), values);

            result = null;
            var best = -1;

            // Set initial values such as a weight of 0 can never win over them
            (
                int Weight,
                int Ordinal
            ) bestValue = (0, int.MinValue);

            // The candidate lists are arrays; index them without an enumerator.
            if (values is IReadOnlyList<string> list)
            {
                for (var index = 0; index < list.Count; index++)
                {
                    var value = list[index];

                    if (value == null) continue;

                    if (
                        TryGetCandidateValue(value, out var candidateValue)
                        && CompareQualities(candidateValue, bestValue) > 0
                    )
                    {
                        result = value;
                        best = index;
                        bestValue = candidateValue;
                    }
                }

                return best;
            }

            var i = 0;

            foreach (var value in values)
            {
                if (value == null)
                {
                    i++;
                    continue;
                }

                if (
                    TryGetCandidateValue(value, out var candidateValue)
                    && CompareQualities(candidateValue, bestValue) > 0
                )
                {
                    result = value;
                    best = i;
                    bestValue = candidateValue;
                }

                i++;
            }

            return best;
        }

        private bool TryGetCandidateValue(string value, out (int Weight, int Ordinal) candidate) =>
            QValues.TryGetValue(value, out candidate) || (UseWildcard && QValues.TryGetValue(Wildcard, out candidate));
    }
}
