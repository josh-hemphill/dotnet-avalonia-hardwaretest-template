using System.ComponentModel;
using System.Globalization;
using System.Xml.Serialization;
using OpenTap;

namespace HardwareTest.OpenTap.Plugins.Basic;

[Display("Channel Average", Groups: ["HardwareTest", "Analyze"],
    Description: "Pass if the average of this execution's intended producer samples meets the inclusive threshold.")]
public sealed class ChannelAverageStep : RuntimeAwareTestStep
{
    private readonly SampleTableCapture _capture = new();

    [Display("Input channel", Order: 1)]
    public string InputChannel { get; set; } = string.Empty;

    [Display("Producer step ID", Order: 2)]
    public Guid ProducerStepId { get; set; }

    [Display("Refuse other publishers", Order: 2.5, Description: "Fail when another step also published the input channel. HardwareTest.Authoring turns this on when it saves a plan, except in an imported procedure that it keeps as the original file.")]
    public bool RefuseOtherPublishers { get; set; }

    [Display("Channel", Order: 3)]
    public string Channel { get; set; } = string.Empty;

    [Display("Unit", Order: 3.5)]
    public string Unit { get; set; } = string.Empty;

    [Display("Threshold", Order: 4)]
    public double Threshold { get; set; } = double.NaN;

    [Browsable(false)]
    [XmlIgnore]
    [AnnotationIgnore]
    public IResultSink SampleCapture => _capture;

    public override void Run()
    {
        WaitIfPaused();
        PlanRun?.WaitForResults();
        try
        {
            if (ProducerStepId == Guid.Empty || string.IsNullOrWhiteSpace(InputChannel))
            {
                throw new InvalidOperationException("CHANNEL_AVERAGE: requires an intended producer and input channel.");
            }

            if (RefuseOtherPublishers) _capture.RequireOnePublisher(InputChannel, StepRun, this);
            var samples = _capture.RowsFor(InputChannel, StepRun, this, ProducerStepId).Select(row => row.Value).ToArray();
            var result = ChannelAverageEvaluator.Evaluate(samples, Threshold);
            Results.Publish("Analyze", ["Mean", "Threshold"], result.Average, Threshold);
            Results.Publish("Scalar", ["Name", "Value", "Unit", "LimitLow"],
                string.IsNullOrWhiteSpace(Channel) ? Name : Channel, result.Average, Unit, Threshold);
            if (!result.Passed) Log.Error("{0}", string.Create(CultureInfo.InvariantCulture, $"mean of '{InputChannel}'={result.Average} < threshold={Threshold}"));
            UpgradeVerdict(result.Passed ? Verdict.Pass : Verdict.Fail);
        }
        catch (InvalidOperationException ex)
        {
            Log.Error("{0}", ex.Message);
            UpgradeVerdict(Verdict.Fail);
        }
    }
}
