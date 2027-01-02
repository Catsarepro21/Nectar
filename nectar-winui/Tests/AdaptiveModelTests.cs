using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public sealed class AdaptiveModelTests
{
    private static AdaptiveContext Sample(byte n) =>
        new([n, n, n, n, n, n, n]);

    [Fact]
    public void ColdStartAndMissingDataAbstain()
    {
        var model = new AdaptiveModel();
        Assert.Null(model.Predict(Sample(0)));
        Assert.Null(model.Predict(new AdaptiveContext([null, null, null, null, null, null, null])));
    }

    [Fact]
    public void LearnsTwoDistinctContexts()
    {
        var model = new AdaptiveModel();
        for (int i = 0; i < 16; i++)
        {
            model.Learn(Sample(1), AdaptiveActivity.Study);
            model.Learn(Sample(5), AdaptiveActivity.Gaming);
        }

        var study = model.Predict(Sample(1));
        var gaming = model.Predict(Sample(5));

        Assert.NotNull(study);
        Assert.Equal(AdaptiveActivity.Study, study.Value.Activity);
        Assert.NotNull(gaming);
        Assert.Equal(AdaptiveActivity.Gaming, gaming.Value.Activity);
        Assert.Null(model.Predict(Sample(255)));
        Assert.Null(model.Predict(Sample(3)));
    }

    [Fact]
    public void BoundedTrainingAndTransitionState()
    {
        var model = new AdaptiveModel();
        for (int i = 0; i < 100_000; i++)
        {
            model.Learn(Sample(2), AdaptiveActivity.Development);
            model.LearnTransition(AdaptiveActivity.Study, AdaptiveActivity.Development);
        }

        Assert.True(model.GetClassSampleCount(AdaptiveActivity.Development) <= AdaptiveModel.MaxClassSamples);
        var next = model.PredictNext(AdaptiveActivity.Study);
        Assert.NotNull(next);
        Assert.Equal(AdaptiveActivity.Development, next.Value.Activity);
        Assert.True(model.ApproximateTableBytes < 4096);
    }

    [Fact]
    public void AmbiguousTrainingAbstains()
    {
        var model = new AdaptiveModel();
        for (int i = 0; i < 16; i++)
        {
            model.Learn(Sample(1), AdaptiveActivity.Study);
            model.Learn(Sample(1), AdaptiveActivity.Gaming);
        }

        Assert.Null(model.Predict(Sample(1)));
    }
}
