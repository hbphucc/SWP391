import { Clock } from "lucide-react";
import { Spin, Empty, Button } from "antd";
import { getStatusTag } from "./invitationStatusTag";
import type { UserData, InvitationResponse } from "./useMatchmakingData";
import type { TeamDto } from "@/components/team/teamTypes";

interface SentInvitesTabProps {
  myTeams: TeamDto[];
  currentUser: UserData | null;
  loadingSent: boolean;
  sentInvites: InvitationResponse[];
  busyAction: string | null;
  onCancelInvite: (id: string) => void;
}

export default function SentInvitesTab({ myTeams, currentUser, loadingSent, sentInvites, busyAction, onCancelInvite }: SentInvitesTabProps) {
  if (loadingSent) {
    return (
      <div className="empty-state">
        <Spin />
        <div className="empty-title" style={{ marginTop: 10 }}>Loading sent invitations...</div>
      </div>
    );
  }

  if (sentInvites.length === 0) {
    return (
      <div className="glass-card" style={{ textAlign: "center", padding: "3rem 1rem" }}>
        <Empty description="No invitations or requests sent yet." />
      </div>
    );
  }

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: "1rem" }}>
      {sentInvites.map((invite) => {
        // A request is the user's own. An invitation comes from a team they are in.
        const { isJoinRequest } = invite;
        const canCancel = isJoinRequest || invite.inviterUserId === currentUser?.id ||
          myTeams.some((team) => team.teamId === invite.teamId && team.leaderId === currentUser?.id);
        return (
        <div key={invite.id} className="glass-card" style={{ display: "flex", justifyContent: "space-between", alignItems: "center", padding: "1.25rem 1.5rem" }}>
          <div>
            <div style={{ display: "flex", alignItems: "center", gap: "0.75rem" }}>
              <span style={{ fontWeight: 700, fontSize: "1rem" }}>
                {isJoinRequest ? `Team: ${invite.teamName}` : invite.inviteeUserName}
              </span>
              <span style={{ fontSize: "0.82rem", color: "var(--color-text-3)" }}>
                {isJoinRequest ? `(Leader: ${invite.inviteeUserName})` : `To join: ${invite.teamName}`}
              </span>
              {getStatusTag(invite.status)}
            </div>
            {invite.message && (
              <div style={{ fontSize: "0.85rem", color: "var(--color-text-2)", marginTop: "0.5rem", fontStyle: "italic" }}>
                &ldquo;{invite.message}&rdquo;
              </div>
            )}
            <div style={{ fontSize: "0.78rem", color: "var(--color-text-3)", marginTop: "0.5rem", display: "flex", alignItems: "center", gap: 4 }}>
              <Clock size={12} /> Sent: {new Date(invite.createdAt).toLocaleString()}
            </div>
          </div>
          <div>
            {invite.status === "Pending" && canCancel && (
              <Button
                danger
                loading={busyAction === `cancel-${invite.id}`}
                disabled={busyAction !== null && busyAction !== `cancel-${invite.id}`}
                onClick={() => onCancelInvite(invite.id)}
              >
                {isJoinRequest ? "Cancel Request" : "Cancel Invitation"}
              </Button>
            )}
          </div>
        </div>
        );
      })}
    </div>
  );
}
