using MatchZy;

namespace MatchZy.Tests;

public class ScoreLogicTests
{
    // team1 played the first half as T; teamSides already has it on CT for the second half.
    [Fact]
    public void SwapPending_GameStillHasTheOldSides() =>
        Assert.Equal(("TERRORIST", "CT"), ScoreLogic.GameSides("CT", "TERRORIST", sidesSwappedBeforeGame: true));

    [Fact]
    public void NextRoundStarted_GameHasTheNewSides() =>
        Assert.Equal(("CT", "TERRORIST"), ScoreLogic.GameSides("CT", "TERRORIST", sidesSwappedBeforeGame: false));

    [Theory]
    [InlineData("CT", "TERRORIST")]
    [InlineData("TERRORIST", "CT")]
    public void NoSwapPending_SidesAreUnchanged(string team1Side, string team2Side) =>
        Assert.Equal((team1Side, team2Side), ScoreLogic.GameSides(team1Side, team2Side, sidesSwappedBeforeGame: false));
}
