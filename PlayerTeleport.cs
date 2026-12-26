using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;

namespace MatchZy;

public static class PlayerTeleport
{
    // Teleports a live T/CT player to a saved position (lineups, .last, .back, .loadpos). The view keeps the full angle, but the
    // body is kept upright: teleporting with a steep pitch otherwise tilts the player model. Returns false for dead players and
    // spectators, which are not moved.
    public static bool TeleportUpright(CCSPlayerController? player, Vector position, QAngle angle)
    {
        if (player == null || !player.IsValid || !player.PawnIsAlive) return false;
        if (player.TeamNum != (byte)CsTeam.Terrorist && player.TeamNum != (byte)CsTeam.CounterTerrorist) return false;
        CCSPlayerPawn? pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid) return false;

        pawn.Teleport(position, angle, new Vector(0, 0, 0));
        // The teleport rotation is re-applied for a few ticks, so a single write would be overwritten.
        // Stop if a respawn/team switch replaces the pawn before those ticks finish.
        KeepBodyUpright(player, pawn.Handle, angle.Y, 6);
        return true;
    }

    private static void KeepBodyUpright(CCSPlayerController player, IntPtr pawnHandle, float yaw, int frames)
    {
        if (frames <= 0 || player == null || !player.IsValid) return;
        if (!player.PlayerPawn.IsValid) return;
        CCSPlayerPawn? pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid || pawn.Handle != pawnHandle) return;
        var node = pawn.CBodyComponent?.SceneNode;
        if (node == null) return;
        node.AbsRotation.X = 0;
        node.AbsRotation.Y = yaw;
        node.AbsRotation.Z = 0;
        Server.NextFrame(() => KeepBodyUpright(player, pawnHandle, yaw, frames - 1));
    }
}
