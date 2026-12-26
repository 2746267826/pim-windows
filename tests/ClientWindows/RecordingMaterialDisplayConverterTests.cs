using System.Globalization;
using Pim.Client.App;
using Pim.Client.Core.Services.Notes;
using Xunit;

namespace Pim.Client.App.Tests;

public sealed class RecordingMaterialDisplayConverterTests
{
    [Theory]
    [InlineData("20261226-note-s0007-c000001-abc.opus")]
    [InlineData("录音 7-1.wav")]
    [InlineData("录音-007-第一段.ogg")]
    public void UsesPersistedRecordingNumberFromAudioName(string displayName)
    {
        var recordingId = Guid.NewGuid();
        var material = CreateMaterial(displayName, recordingId, segment: 1, chunk: 1);
        var converter = new RecordingMaterialDisplayConverter();

        var value = converter.Convert(
            [material, new[] { material }],
            typeof(string),
            parameter: null,
            CultureInfo.InvariantCulture);

        Assert.Equal(
            $"录音 7 · 内部段 1 · 文件 1 · {displayName}",
            value);
    }

    [Fact]
    public void KeepsPersistedNumberAfterEarlierRecordingWasDeleted()
    {
        var currentRecordingId = Guid.NewGuid();
        var current = CreateMaterial(
            "20261226-note-s0007-c000001-abc.opus",
            currentRecordingId,
            segment: 2,
            chunk: 1);
        var converter = new RecordingMaterialDisplayConverter();

        var value = converter.Convert(
            [current, new[] { current }],
            typeof(string),
            parameter: null,
            CultureInfo.InvariantCulture);

        Assert.Contains("录音 7 · 内部段 2 · 文件 1", Assert.IsType<string>(value));
    }

    private static LocalNoteMaterial CreateMaterial(
        string displayName,
        Guid recordingId,
        int segment,
        int chunk)
        => new()
        {
            MaterialId = Guid.NewGuid(),
            Kind = LocalNoteMaterialKind.RecordingSegment,
            DisplayName = displayName,
            ContentSha256 = "sha256",
            RelativePath = displayName,
            MediaType = "audio/ogg",
            Length = 1,
            AddedAt = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero),
            RecordingId = recordingId,
            RecordingSegment = segment,
            RecordingChunkIndex = chunk,
        };
}
