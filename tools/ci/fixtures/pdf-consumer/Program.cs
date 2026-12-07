using HardwareTest.Reporting.Pdf;

var figure = new WaveformFigure("Voltage sweep", "Frequency", "Hz", "V", "Fixture", false, true,
    [new WaveformFigureTrace("Measured", "Fixture A", [new(1, 2), new(2, 3)])],
    Lower: [new(1, 1), new(2, 1)], Upper: [new(1, 4), new(2, 4)]);
var pdf = await figure.CompilePdfAsync(dataDirectory: null);
if (!pdf.AsSpan().StartsWith("%PDF-"u8))
    throw new InvalidDataException("The NuGet package did not render a waveform PDF.");

Console.WriteLine($"Waveform PDF rendered from the installed NuGet package ({pdf.Length} bytes).");
