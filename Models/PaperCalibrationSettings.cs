using System;
using System.Collections.Generic;

namespace FicheroStudio.Models;

public enum PaperStockMode
{
    ContinuousPaper,
    DieCutStickyLabels
}

/// <summary>
/// Manual calibration values are expressed in printer dots, not millimetres.
/// At 203 dpi, 8 dots are approximately 1 mm.
/// </summary>
public sealed record PaperCalibrationSettings
{
    public PaperStockMode StockMode { get; init; } = PaperStockMode.ContinuousPaper;

    /// <summary>
    /// Extra feed before the raster begins. Positive values move the print
    /// start farther down the roll. Applied only for sticky-label mode.
    /// </summary>
    public int LabelTopOffsetDots { get; init; }

    /// <summary>
    /// Feed after a completed label, to position the next label at the tear/
    /// print position. This is a manual value; it is not sensor auto-detection.
    /// </summary>
    public int LabelAdvanceAfterPrintDots { get; init; }

    /// <summary>Optional user-entered label pitch for reference only.</summary>
    public int LabelPitchDots { get; init; }

    public void Validate()
    {
        if (LabelTopOffsetDots is < 0 or > 2048)
            throw new ArgumentOutOfRangeException(nameof(LabelTopOffsetDots));
        if (LabelAdvanceAfterPrintDots is < 0 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(LabelAdvanceAfterPrintDots));
        if (LabelPitchDots is < 0 or > 8192)
            throw new ArgumentOutOfRangeException(nameof(LabelPitchDots));
    }
}

public static class EscPosFeedCommandBuilder
{
    /// <summary>
    /// ESC J n feeds n dot rows. n is one byte, so larger movements are split
    /// into multiple commands. The existing V1.08 experiment used ESC J 80;
    /// multi-command movement still requires physical validation.
    /// </summary>
    public static IReadOnlyList<byte[]> BuildFeedCommands(int dots)
    {
        if (dots < 0 || dots > 4096)
            throw new ArgumentOutOfRangeException(nameof(dots));

        var commands = new List<byte[]>();
        while (dots > 0)
        {
            int step = Math.Min(255, dots);
            commands.Add(new[] { (byte)0x1B, (byte)0x4A, (byte)step });
            dots -= step;
        }
        return commands;
    }
}
