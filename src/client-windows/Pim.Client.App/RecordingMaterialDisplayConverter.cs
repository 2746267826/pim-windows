using System.Collections;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using Pim.Client.Core.Services.Notes;

namespace Pim.Client.App;

public sealed class RecordingMaterialDisplayConverter : IMultiValueConverter
{
    public object Convert(
        object[] values,
        Type targetType,
        object? parameter,
        CultureInfo culture)
    {
        if (values.Length == 0
            || values[0] is not LocalNoteMaterial material)
        {
            return string.Empty;
        }

        if (material.Kind is not (LocalNoteMaterialKind.Recording
            or LocalNoteMaterialKind.RecordingSegment))
        {
            return material.DisplayName;
        }

        var materials = values.Length > 1
            && values[1] is IEnumerable source
            ? source.OfType<LocalNoteMaterial>().ToArray()
            : [material];
        var recordings = materials
            .Where(candidate => candidate.Kind is LocalNoteMaterialKind.Recording
                or LocalNoteMaterialKind.RecordingSegment)
            .GroupBy(RecordingKey)
            .OrderBy(group => group.Min(candidate => candidate.AddedAt))
            .ThenBy(group => group.Min(candidate => candidate.MaterialId))
            .ToArray();
        var recordingKey = RecordingKey(material);
        var explicitNumbers = recordings
            .Select(group => group
                .Select(candidate => TryGetPersistedRecordingNumber(candidate.DisplayName, out var number)
                    ? number
                    : 0)
                .FirstOrDefault(number => number > 0))
            .ToArray();
        var usedNumbers = explicitNumbers
            .Where(number => number > 0)
            .ToHashSet();
        var displayNumbers = new int[recordings.Length];
        var nextFallback = 1;
        for (var index = 0; index < recordings.Length; index++)
        {
            if (explicitNumbers[index] > 0)
            {
                displayNumbers[index] = explicitNumbers[index];
                continue;
            }

            while (usedNumbers.Contains(nextFallback))
            {
                nextFallback++;
            }

            displayNumbers[index] = nextFallback;
            usedNumbers.Add(nextFallback);
            nextFallback++;
        }

        var recordingIndex = Array.FindIndex(
            recordings,
            group => group.Key == recordingKey);
        var recordingNumber = recordingIndex >= 0
            ? displayNumbers[recordingIndex]
            : 1;
        if (recordingNumber <= 0)
        {
            recordingNumber = 1;
        }

        return $"录音 {recordingNumber} · 内部段 {material.RecordingSegment ?? 1} · "
            + $"文件 {material.RecordingChunkIndex ?? 1} · {material.DisplayName}";
    }

    public object[] ConvertBack(
        object value,
        Type[] targetTypes,
        object? parameter,
        CultureInfo culture)
        => [.. targetTypes.Select(_ => DependencyProperty.UnsetValue)];

    private static Guid RecordingKey(LocalNoteMaterial material)
        => material.RecordingId is { } recordingId
            && recordingId != Guid.Empty
            ? recordingId
            : material.MaterialId;

    private static bool TryGetPersistedRecordingNumber(string displayName, out int number)
    {
        var name = Path.GetFileNameWithoutExtension(displayName);
        var markerIndex = name.IndexOf("-s", StringComparison.OrdinalIgnoreCase);
        while (markerIndex >= 0)
        {
            var digitStart = markerIndex + 2;
            var digitEnd = digitStart;
            while (digitEnd < name.Length && char.IsAsciiDigit(name[digitEnd]))
            {
                digitEnd++;
            }

            if (digitEnd > digitStart
                && digitEnd < name.Length
                && name[digitEnd] == '-'
                && int.TryParse(
                    name.AsSpan(digitStart, digitEnd - digitStart),
                    out number)
                && number > 0)
            {
                return true;
            }

            markerIndex = name.IndexOf(
                "-s",
                markerIndex + 2,
                StringComparison.OrdinalIgnoreCase);
        }

        var recoveredName = name.TrimStart();
        if (recoveredName.StartsWith("录音", StringComparison.Ordinal))
        {
            var index = 2;
            while (index < recoveredName.Length
                && (char.IsWhiteSpace(recoveredName[index])
                    || recoveredName[index] is '-' or '－'))
            {
                index++;
            }

            var digitStart = index;
            while (index < recoveredName.Length && char.IsAsciiDigit(recoveredName[index]))
            {
                index++;
            }

            if (index > digitStart
                && (index == recoveredName.Length
                    || recoveredName[index] is '-' or '－')
                && int.TryParse(
                    recoveredName.AsSpan(digitStart, index - digitStart),
                    out number)
                && number > 0)
            {
                return true;
            }
        }

        number = 0;
        return false;
    }
}
