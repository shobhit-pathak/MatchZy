namespace MatchZy
{
    // Which in-game side (CT or TERRORIST) the game still has each MatchZy team on. This file must not depend on
    // CounterStrikeSharp so that it can be unit tested (see tests/).
    public static class ScoreLogic
    {
        // At the end of the last round of a half MatchZy updates its side mapping (teamSides), but the game moves the
        // players and the team scores to the new sides only when the next round starts. Until then both are still on each
        // team's old side.
        public static (string team1Side, string team2Side) GameSides(string team1Side, string team2Side, bool sidesSwappedBeforeGame)
        {
            return sidesSwappedBeforeGame ? (team2Side, team1Side) : (team1Side, team2Side);
        }
    }
}
