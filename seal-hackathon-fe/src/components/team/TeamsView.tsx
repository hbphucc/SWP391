"use client";
import { AlertCircle, Plus, RefreshCw } from "lucide-react";
import { useTeamsData } from "./useTeamsData";
import NoTeamView from "./NoTeamView";
import TeamHeaderBar from "./TeamHeaderBar";
import TeamSelector from "./TeamSelector";
import CreateTeamDrawer from "./CreateTeamDrawer";
import TeamFinalResultsBanner from "./TeamFinalResultsBanner";
import TeamMembersPanel from "./TeamMembersPanel";
import MentorJudgePanels from "./MentorJudgePanels";
import AddMemberPanel from "./AddMemberPanel";
import KickRequestModal from "./KickRequestModal";
import PendingInvitesBanner from "@/components/dashboard/PendingInvitesBanner";
import TeamChatPanel from "./TeamChatPanel";

export default function TeamsView() {
  const {
    currentUser, myTeams, myTeam, loading, teamsError, submitting,
    createDrawerOpen, setCreateDrawerOpen,
    memberCodeToAdd, draftTeamName, setDraftTeamName,
    newLeaderCodeOrEmail, setNewLeaderCodeOrEmail,
    receivedInvites,
    mentoringTeams, judgingTeams,
    kickModalOpen, setKickModalOpen, setMemberToKick, kickReason, setKickReason,
    memberSuggestions, showMemberSuggestions,
    categories, hasActiveEvents, isLeader, canModifyMembers, canKickMembers, canLeave, showActions,
    loadPage,
    handleAcceptInvite, handleDeclineInvite,
    handleMemberInputChange, selectMemberSuggestion,
    handleAddMember, handleRemoveMember, handleSubmitKickRequest,
    handleUpdateTeam, handleLeaveTeam, handleTransferLeader,
  } = useTeamsData();

  if (loading) {
    return (
      <div className="empty-state">
        <span className="spinner" />
        <div className="empty-title">Loading team</div>
      </div>
    );
  }

  if (!currentUser) return null;

  if (!myTeam) {
    // Without an answer we cannot say that the user has no team.
    if (teamsError) {
      return (
        <div className="empty-state">
          <AlertCircle size={48} className="empty-icon" />
          <div className="empty-title">Could not load your teams</div>
          <div className="empty-desc">{teamsError.message}</div>
          <button className="btn btn-secondary" onClick={loadPage}>
            <RefreshCw size={15} /> Retry
          </button>
        </div>
      );
    }

    return (
      <NoTeamView
        currentUser={currentUser}
        receivedInvites={receivedInvites}
        mentoringTeams={mentoringTeams}
        judgingTeams={judgingTeams}
        categories={categories}
        hasActiveEvents={hasActiveEvents}
        createDrawerOpen={createDrawerOpen}
        setCreateDrawerOpen={setCreateDrawerOpen}
        onAcceptInvite={handleAcceptInvite}
        onDeclineInvite={handleDeclineInvite}
        onLoadPage={loadPage}
      />
    );
  }

  return (
    <div style={{ maxWidth: 900 }}>
      <TeamSelector teams={myTeams} team={myTeam} />

      <TeamHeaderBar
        myTeam={myTeam}
        isLeader={isLeader}
        loading={loading}
        submitting={submitting}
        canLeave={canLeave}
        onRefresh={loadPage}
        onLeaveTeam={handleLeaveTeam}
      />

      <TeamFinalResultsBanner myTeam={myTeam} />

      <PendingInvitesBanner
        invites={receivedInvites}
        myTeams={myTeams}
        currentUserId={currentUser.id}
        onAccept={handleAcceptInvite}
        onDecline={handleDeclineInvite}
      />

      <TeamMembersPanel
        myTeam={myTeam}
        currentUser={currentUser}
        canModifyMembers={canModifyMembers}
        canKickMembers={canKickMembers}
        canLeave={canLeave}
        showActions={showActions}
        submitting={submitting}
        draftTeamName={draftTeamName}
        setDraftTeamName={setDraftTeamName}
        onUpdateTeam={handleUpdateTeam}
        newLeaderCodeOrEmail={newLeaderCodeOrEmail}
        setNewLeaderCodeOrEmail={setNewLeaderCodeOrEmail}
        onTransferLeader={handleTransferLeader}
        onLeaveTeam={handleLeaveTeam}
        onRemoveMember={handleRemoveMember}
      />

      {/* Read-only now: an organiser allocates mentors per round, so the team sees
          who it was given rather than choosing. */}
      <MentorJudgePanels myTeam={myTeam} isLeader={isLeader} />

      <div style={{ marginTop: "2rem", marginBottom: "2rem" }}>
        <TeamChatPanel
          teamId={myTeam.teamId}
          disabled={myTeam.eventStatus === "Completed" || myTeam.eventStatus === "Cancelled"}
        />
      </div>

      {canModifyMembers && (
        <AddMemberPanel
          memberCodeToAdd={memberCodeToAdd}
          onMemberInputChange={handleMemberInputChange}
          onSelectSuggestion={selectMemberSuggestion}
          memberSuggestions={memberSuggestions}
          showMemberSuggestions={showMemberSuggestions}
          submitting={submitting}
          onAddMember={handleAddMember}
        />
      )}

      {hasActiveEvents && (
        <button className="btn btn-secondary" onClick={() => setCreateDrawerOpen(true)}>
          <Plus size={16} /> Create a team for another event
        </button>
      )}
      <CreateTeamDrawer
        open={createDrawerOpen}
        onClose={() => setCreateDrawerOpen(false)}
        onSuccess={loadPage}
        categories={categories}
      />

      <KickRequestModal
        open={kickModalOpen}
        onClose={() => {
          if (!submitting) {
            setKickModalOpen(false);
            setMemberToKick(null);
            setKickReason("");
          }
        }}
        onSubmit={handleSubmitKickRequest}
        submitting={submitting}
        kickReason={kickReason}
        setKickReason={setKickReason}
      />
    </div>
  );
}
