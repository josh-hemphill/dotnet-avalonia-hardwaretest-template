using HardwareTest.Authoring;
using HardwareTest.Core.Spectra;
using Xunit;

namespace HardwareTest.Authoring.Tests;

public sealed class SpectrumEnvelopeDraftTests
{
    [Fact]
    public void Edits_and_previews_frequency_and_excursion_policies()
    {
        var draft = new SpectrumEnvelopeDraft(null, writable: true)
        {
            Id = "example",
            MetricKey = "spectrum",
            EditedBy = "Fixture maintainer",
            ChangeReason = "Add relative carrier",
            Knots = "100,0,-1,1\n120,0,-1,1",
            Bands = "Band,100,120,2,10,3,0.25,0.5",
            FrequencyKey = "carrier",
            FrequencyUnit = "kHz",
            FrequencyMinimum = "0.1",
            FrequencyMaximum = "0.14",
            FrequencyAnchor = "100",
            FrequencyPreviewValue = "0.13"
        };

        var declaration = draft.ToEnvelope(DateTimeOffset.UnixEpoch);
        Assert.Null(SpectrumEnvelopeEvaluator.DeclarationError([declaration]));
        Assert.Equal("Band: 130–150 Hz", draft.PreviewFrequency(draft.ToEnvelope(DateTimeOffset.UnixEpoch)));
        var reopened = new SpectrumEnvelopeDraft(declaration, writable: true) { EditedBy = "Another maintainer", ChangeReason = "Review" };
        var edited = reopened.ToEnvelope(DateTimeOffset.UnixEpoch);
        Assert.Equal(declaration.FrequencyBinding, edited.FrequencyBinding);
        Assert.Equal(declaration.Bands, edited.Bands);
        Assert.Equal(2, edited.Revision);
    }
}
