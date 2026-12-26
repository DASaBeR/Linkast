// SPDX-License-Identifier: GPL-3.0-or-later
using Linkast.Core.Settings;

namespace Linkast.Core.Tests;

public class RecordingFormatSettingsTests
{
    [Fact]
    public void Recordings_are_mp4_unless_chosen_otherwise() =>
        Assert.Equal(RecordingFormat.Mp4, new LinkastSettings().Stream.RecordingFormat);

    [Theory]
    [InlineData(RecordingFormat.Mkv, "x.mkv")]
    [InlineData(RecordingFormat.Mp4, "x.mp4")]
    public void The_file_name_follows_the_format(RecordingFormat format, string like) =>
        Assert.Equal(Path.GetExtension(like), Path.GetExtension(RecordingFiles.NewPath(Path.GetTempPath(), new DateTime(2026, 1, 2, 3, 4, 5), format: format)));
}
