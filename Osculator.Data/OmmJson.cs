// Copyright (c) 2026 ktsu-dev contributors

namespace ktsu.Osculator.Data;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ktsu.Osculator.Core.Elements;
using ktsu.Osculator.Core.Time;

/// <summary>
/// Reads element sets from the Orbit Mean-Elements Message JSON that CelesTrak and Space-Track
/// distribute.
/// </summary>
/// <remarks>
/// The JSON form usually carries <em>more</em> precision than the fixed-column two-line element
/// format for some fields: it is generated from the originating values rather than by re-reading the
/// text, so eccentricity gains a decimal and the drag term gains three significant digits. Mean
/// motion and its first derivative are identical in both. Anything computing the data error term
/// therefore has to know which representation it read. See <see cref="ElementFieldQuantization"/>.
/// Not every record has that precision, though, so each record's format is decided from what it
/// carries; see <see cref="FormatOf"/>.
/// </remarks>
public static class OmmJson
{
	private static readonly JsonSerializerOptions Options = new()
	{
		PropertyNameCaseInsensitive = false,
		NumberHandling = JsonNumberHandling.AllowReadingFromString,
	};

	/// <summary>
	/// Reads every element set in an OMM JSON document.
	/// </summary>
	/// <param name="json">The document text, which may be a single object or an array of them.</param>
	/// <returns>The element sets, in document order.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
	/// <exception cref="JsonException"><paramref name="json"/> is not valid OMM JSON.</exception>
	public static IReadOnlyList<ElementSet> Read(string json)
	{
		List<ElementSet> result = [];

		foreach ((ElementSet elements, string _) in ReadWithSource(json))
		{
			result.Add(elements);
		}

		return result;
	}

	/// <summary>
	/// Reads every element set in an OMM JSON document, each paired with the text it came from.
	/// </summary>
	/// <param name="json">The document text, which may be a single object or an array of them.</param>
	/// <returns>The element sets and their source records, in document order.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
	/// <exception cref="JsonException"><paramref name="json"/> is not valid OMM JSON.</exception>
	/// <remarks>
	/// The source text is what <see cref="ktsu.Osculator.Data.CelesTrak.SnapshotStore"/> archives.
	/// Keeping it means the archive holds what the service served rather than this file's reading of
	/// it, so a parser that later turns out to have been wrong can be re-run over the same bytes.
	/// </remarks>
	public static IReadOnlyList<(ElementSet Elements, string Source)> ReadWithSource(string json)
	{
		Ensure.NotNull(json);

		using JsonDocument document = JsonDocument.Parse(json);
		JsonElement root = document.RootElement;

		List<(ElementSet, string)> result = [];

		if (root.ValueKind == JsonValueKind.Array)
		{
			foreach (JsonElement element in root.EnumerateArray())
			{
				result.Add((ToElementSet(Deserialize(element)), element.GetRawText()));
			}

			return result;
		}

		result.Add((ToElementSet(Deserialize(root)), root.GetRawText()));

		return result;
	}

	/// <summary>Turns one JSON object into the wire shape.</summary>
	/// <param name="element">The object.</param>
	/// <returns>The record.</returns>
	/// <exception cref="JsonException">The element was not an element set.</exception>
	private static OmmRecord Deserialize(JsonElement element) =>
		element.Deserialize<OmmRecord>(Options) ?? throw new JsonException("Document contained no element set.");

	private static ElementSet ToElementSet(OmmRecord record)
	{
		DateTime epoch = EpochOf(record);

		return new()
		{
			ObjectName = record.ObjectName ?? string.Empty,
			ObjectId = record.ObjectId ?? string.Empty,
			NoradCatalogId = record.NoradCatalogId,
			Epoch = epoch,
			EpochJulianDate = JulianDate.FromUtc(epoch),
			MeanMotion = record.MeanMotion,
			Eccentricity = record.Eccentricity,
			Inclination = record.Inclination,
			RightAscensionOfAscendingNode = record.RaOfAscNode,
			ArgumentOfPericenter = record.ArgOfPericenter,
			MeanAnomaly = record.MeanAnomaly,
			BStar = record.BStar,
			MeanMotionDot = record.MeanMotionDot,
			MeanMotionDdot = record.MeanMotionDdot,
			RevolutionAtEpoch = record.RevAtEpoch,
			ElementSetNumber = record.ElementSetNo,
			Format = FormatOf(record),
		};
	}

	/// <summary>
	/// Decides which precision a record carries, from the record rather than from the container.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns><see cref="ElementSetFormat.Tle"/> when the record only carries two-line precision,
	/// otherwise <see cref="ElementSetFormat.Omm"/>.</returns>
	/// <remarks>
	/// <para>
	/// OMM JSON is not always generated from the originating values. Space-Track's history serves
	/// sets that were converted from two-line elements, and <see cref="OmmJsonWriter"/> writes an
	/// element set read from two lines with the digits it had. Tagging those <see cref="ElementSetFormat.Omm"/>
	/// would perturb them by a tenth of their real eccentricity step and a thousandth of their drag
	/// step, understating the data term, where a wrong guess must overstate it (#191).
	/// </para>
	/// <para>
	/// A record is two-line precision when it carries <c>TLE_LINE1</c> and <c>TLE_LINE2</c>, as
	/// Space-Track's do, or when its eccentricity is a whole number of 1e-7 steps and its drag term
	/// has no more than five significant digits. An OMM-native record that happens to round to both
	/// is read as two-line precision, which overstates its data term and is therefore the safe error.
	/// </para>
	/// </remarks>
	private static ElementSetFormat FormatOf(OmmRecord record)
	{
		bool carriesTleLines = !string.IsNullOrWhiteSpace(record.TleLine1) && !string.IsNullOrWhiteSpace(record.TleLine2);

		return carriesTleLines || (HasTleEccentricityDigits(record.Eccentricity) && HasTleDragDigits(record.BStar))
			? ElementSetFormat.Tle
			: ElementSetFormat.Omm;
	}

	/// <summary>
	/// How far from a two-line value, as a fraction of the last two-line digit, a number may sit and
	/// still count as one. It absorbs the round-off of a value computed rather than read, such as
	/// <see cref="TleParser"/>'s drag term, which is its mantissa times a power of ten; an OMM-native
	/// value differs from the nearest two-line value by at least a tenth of a digit.
	/// </summary>
	private const double TleDigitTolerance = 1e-6;

	/// <summary>Whether an eccentricity is a whole number of the two-line format's 1e-7 steps.</summary>
	/// <param name="eccentricity">The eccentricity as read.</param>
	/// <returns>True when seven decimals spell it.</returns>
	private static bool HasTleEccentricityDigits(double eccentricity)
	{
		double steps = eccentricity * 1e7;
		return Math.Abs(steps - Math.Round(steps)) <= TleDigitTolerance;
	}

	/// <summary>Whether a drag term has no more significant digits than the two-line format's five.</summary>
	/// <param name="bStar">The drag term as read.</param>
	/// <returns>True when five significant digits spell it.</returns>
	private static bool HasTleDragDigits(double bStar)
	{
		if (bStar == 0.0 || !double.IsFinite(bStar))
		{
			return bStar == 0.0;
		}

		double lastDigit = Math.Pow(10.0, Math.Floor(Math.Log10(Math.Abs(bStar))) - 4.0);
		double digits = bStar / lastDigit;
		return Math.Abs(digits - Math.Round(digits)) <= TleDigitTolerance;
	}

	/// <summary>
	/// Every spelling of an ISO-8601 instant the reader accepts: whole seconds or a fraction of one
	/// to seven digits, each with no designator, <c>Z</c>, or a numeric offset (<c>K</c> matches all
	/// three). Seven digits is the resolution of a <see cref="DateTime"/> tick.
	/// </summary>
	private static readonly string[] EpochFormats =
	[
		"yyyy-MM-ddTHH:mm:ssK",
		"yyyy-MM-ddTHH:mm:ss.fK",
		"yyyy-MM-ddTHH:mm:ss.ffK",
		"yyyy-MM-ddTHH:mm:ss.fffK",
		"yyyy-MM-ddTHH:mm:ss.ffffK",
		"yyyy-MM-ddTHH:mm:ss.fffffK",
		"yyyy-MM-ddTHH:mm:ss.ffffffK",
		"yyyy-MM-ddTHH:mm:ss.fffffffK",
	];

	/// <summary>
	/// Reads an OMM record's epoch, which the standard writes as an ISO-8601 instant.
	/// </summary>
	/// <param name="record">The record.</param>
	/// <returns>The epoch, in UTC.</returns>
	/// <exception cref="JsonException">The record carried no <c>EPOCH</c>, or one that is not an ISO-8601 instant.</exception>
	/// <remarks>
	/// CelesTrak writes six fractional digits and no designator, but nothing in the standard fixes
	/// either, and a proxy or another distributor may write three digits or <c>+00:00</c>. A failure
	/// is raised as <see cref="JsonException"/> rather than <see cref="FormatException"/> because
	/// that is the one exception <see cref="Read"/> documents, and the CelesTrak client's
	/// stale-copy fallback catches exactly it: anything else escapes and loses the good cached set.
	/// </remarks>
	private static DateTime EpochOf(OmmRecord record)
	{
		string text = record.Epoch ?? throw new JsonException("Element set carried no EPOCH.");

		return DateTimeOffset.TryParseExact(
			text,
			EpochFormats,
			CultureInfo.InvariantCulture,
			DateTimeStyles.AssumeUniversal,
			out DateTimeOffset epoch)
			? epoch.UtcDateTime
			: throw new JsonException($"Element set's EPOCH '{text}' is not an ISO-8601 instant.");
	}

	/// <summary>
	/// The wire shape. Internal so its members need no public documentation, and so the mapping to
	/// <see cref="ElementSet"/> stays the only way in.
	/// </summary>
	/// <remarks>
	/// Every field SGP4 or the catalogue cannot do without is <see cref="JsonRequiredAttribute"/>.
	/// Without it an absent property deserializes as zero, and a truncated or reshaped body that
	/// still carries an <c>EPOCH</c> reads as an element set with a mean motion of zero, filed under
	/// object 0 — which passes the CelesTrak client's parse-before-cache check and replaces a good
	/// cached copy. <c>MEAN_MOTION_DDOT</c>, <c>REV_AT_EPOCH</c> and <c>ELEMENT_SET_NO</c> stay
	/// optional, as the standard has them, and so does <c>MEAN_MOTION_DOT</c>, which SGP4 never reads.
	/// </remarks>
	internal sealed class OmmRecord
	{
		[JsonPropertyName("OBJECT_NAME")] public string? ObjectName { get; set; }
		[JsonPropertyName("OBJECT_ID")] public string? ObjectId { get; set; }
		[JsonPropertyName("EPOCH"), JsonRequired] public string? Epoch { get; set; }
		[JsonPropertyName("MEAN_MOTION"), JsonRequired] public double MeanMotion { get; set; }
		[JsonPropertyName("ECCENTRICITY"), JsonRequired] public double Eccentricity { get; set; }
		[JsonPropertyName("INCLINATION"), JsonRequired] public double Inclination { get; set; }
		[JsonPropertyName("RA_OF_ASC_NODE"), JsonRequired] public double RaOfAscNode { get; set; }
		[JsonPropertyName("ARG_OF_PERICENTER"), JsonRequired] public double ArgOfPericenter { get; set; }
		[JsonPropertyName("MEAN_ANOMALY"), JsonRequired] public double MeanAnomaly { get; set; }
		[JsonPropertyName("NORAD_CAT_ID"), JsonRequired] public int NoradCatalogId { get; set; }
		[JsonPropertyName("BSTAR"), JsonRequired] public double BStar { get; set; }
		[JsonPropertyName("MEAN_MOTION_DOT")] public double MeanMotionDot { get; set; }
		[JsonPropertyName("MEAN_MOTION_DDOT")] public double MeanMotionDdot { get; set; }
		[JsonPropertyName("REV_AT_EPOCH")] public int RevAtEpoch { get; set; }
		[JsonPropertyName("ELEMENT_SET_NO")] public int ElementSetNo { get; set; }
		[JsonPropertyName("TLE_LINE1")] public string? TleLine1 { get; set; }
		[JsonPropertyName("TLE_LINE2")] public string? TleLine2 { get; set; }
	}
}
