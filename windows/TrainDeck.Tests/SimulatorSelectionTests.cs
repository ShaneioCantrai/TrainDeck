using TrainDeck.BridgeApp;
using Xunit;

namespace TrainDeck.Tests;

public sealed class SimulatorSelectionTests
{
    [Fact]
    public void ForegroundReadySimulatorWins()
    {
        var selected = BridgeService.SelectActiveSimulator(
            TrainSimulator.TrainSimWorld,
            TrainSimulator.OpenBve,
            [TrainSimulator.TrainSimWorld, TrainSimulator.OpenBve]);

        Assert.Equal(TrainSimulator.OpenBve, selected);
    }

    [Fact]
    public void CurrentSimulatorRemainsStickyWhenForegroundIsNotReady()
    {
        var selected = BridgeService.SelectActiveSimulator(
            TrainSimulator.OpenRails,
            TrainSimulator.OpenBve,
            [TrainSimulator.OpenRails]);

        Assert.Equal(TrainSimulator.OpenRails, selected);
    }

    [Fact]
    public void SoleReadySimulatorIsSelectedWithoutForegroundMatch()
    {
        var selected = BridgeService.SelectActiveSimulator(
            TrainSimulator.None,
            TrainSimulator.None,
            [TrainSimulator.OpenBve]);

        Assert.Equal(TrainSimulator.OpenBve, selected);
    }

    [Fact]
    public void MultipleBackgroundSimulatorsRemainUnselected()
    {
        var selected = BridgeService.SelectActiveSimulator(
            TrainSimulator.None,
            TrainSimulator.None,
            [TrainSimulator.TrainSimWorld, TrainSimulator.OpenRails]);

        Assert.Equal(TrainSimulator.None, selected);
    }
}
