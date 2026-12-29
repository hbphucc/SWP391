import { useEffect, useMemo, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { App } from "antd";
import { apiRequest, fetchCurrentUser } from "@/lib/api";
import { teamPermissions, type EventDto, type InvitationResponse, type MemberSuggestion, type TeamDto, type TeamMember } from "./teamTypes";
import { useMyTeams } from "./useMyTeams";

export function useTeamsData() {
  const { message, modal } = App.useApp();
  const queryClient = useQueryClient();
  const [submitting, setSubmitting] = useState(false);
  const [createDrawerOpen, setCreateDrawerOpen] = useState(false);
  const [memberCodeToAdd, setMemberCodeToAdd] = useState("");
  // Belongs to one team, so switching to another starts from that team's own name.
  const [nameDraft, setNameDraft] = useState<{ teamId: string; name: string } | null>(null);
  const [newLeaderCodeOrEmail, setNewLeaderCodeOrEmail] = useState("");

  const { data: currentUser = null } = useQuery({ queryKey: ["current-user"], queryFn: fetchCurrentUser });
  const { data: events = [] } = useQuery({ queryKey: ["events"], queryFn: () => apiRequest<EventDto[]>("/Events") });

  // Polled so that an accepted invitation or an approval shows without a manual refresh.
  const {
    teams: myTeams, team: myTeam, isSuccess: teamSettled, isLoading: loading, error: teamsError,
  } = useMyTeams({ refetchInterval: 3000 });
  const hasTeam = !!myTeam;
  const draftTeamName = nameDraft?.teamId === myTeam?.teamId ? nameDraft?.name ?? "" : myTeam?.teamName ?? "";
  const setDraftTeamName = (name: string) => {
    if (myTeam) setNameDraft({ teamId: myTeam.teamId, name });
  };
  const roles = currentUser?.roles ?? [];
  const isMentor = roles.includes("Mentor");
  const isJudge = roles.includes("Judge");

  const { data: rawReceived = [] } = useQuery({
    queryKey: ["team-invitations-received"],
    queryFn: () => apiRequest<InvitationResponse[]>("/teams/invitations/received"),
    enabled: !isMentor && !isJudge,
    refetchInterval: 3000,
  });
  const receivedInvites = useMemo(() => rawReceived.filter((inv) => inv.status === "Pending"), [rawReceived]);

  // Role-scoped lists only matter when the user has no team of their own.
  const { data: mentoringTeams = [] } = useQuery({
    queryKey: ["teams-mentoring"],
    queryFn: () => apiRequest<TeamDto[]>("/teams/mentoring"),
    enabled: teamSettled && !hasTeam && isMentor,
  });
  const { data: judgingTeams = [] } = useQuery({
    queryKey: ["teams-judging"],
    queryFn: () => apiRequest<TeamDto[]>("/teams/judging"),
    enabled: teamSettled && !hasTeam && isJudge,
  });

  const reloadTeamData = () => {
    void queryClient.invalidateQueries({ queryKey: ["my-teams"] });
    void queryClient.invalidateQueries({ queryKey: ["team-invitations-received"] });
    void queryClient.invalidateQueries({ queryKey: ["teams-mentoring"] });
    void queryClient.invalidateQueries({ queryKey: ["teams-judging"] });
  };

  // Teams no longer pick their own mentor — an organiser allocates mentors per
  // round from the admin assignments screen — so there is no mentor picker, no
  // invitation to accept, and nothing here to hold its state.

  // Kick Request states
  const [kickModalOpen, setKickModalOpen] = useState(false);
  const [memberToKick, setMemberToKick] = useState<TeamMember | null>(null);
  const [kickReason, setKickReason] = useState("");
  const [memberSuggestions, setMemberSuggestions] = useState<MemberSuggestion[]>([]);
  const [showMemberSuggestions, setShowMemberSuggestions] = useState(false);

  useEffect(() => {
    const handleOutsideClick = () => {
      setMemberSuggestions([]);
      setShowMemberSuggestions(false);
    };
    window.addEventListener("click", handleOutsideClick);
    return () => window.removeEventListener("click", handleOutsideClick);
  }, []);

  const handleMemberInputChange = async (val: string) => {
    setMemberCodeToAdd(val);
    if (!val.trim() || !myTeam?.category?.categoryId) {
      setMemberSuggestions([]);
      setShowMemberSuggestions(false);
      return;
    }
    setShowMemberSuggestions(true);
    try {
      const res = await apiRequest<MemberSuggestion[]>(
        `/teams/members/search?query=${encodeURIComponent(val)}&categoryId=${myTeam.category.categoryId}`
      );
      setMemberSuggestions(res);
    } catch {
      setMemberSuggestions([]);
    }
  };

  const selectMemberSuggestion = (user: MemberSuggestion, e: React.MouseEvent) => {
    e.stopPropagation();
    e.preventDefault();
    // No student code means the full email was typed to find them, so keep it.
    if (user.studentCode) setMemberCodeToAdd(user.studentCode);
    setMemberSuggestions([]);
    setShowMemberSuggestions(false);
  };

  // A person joins an event with one team, so only the other events are on offer.
  const categories = useMemo(
    () =>
      events.filter((event) => !myTeams.some((team) => team.category.eventId === event.eventId)).flatMap((event) =>
        event.categories.map((category) => ({
          ...category,
          eventId: event.eventId,
          eventName: event.eventName,
          registrationEndDate: event.registrationEndDate,
        })),
      ),
    [events, myTeams],
  );

  const hasActiveEvents = useMemo(() => {
    const now = new Date();
    return categories.some(c => new Date(c.registrationEndDate) >= now);
  }, [categories]);

  const { isLeader, canModifyMembers, canKickMembers, canLeave } = myTeam
    ? teamPermissions(myTeam, currentUser?.id)
    : { isLeader: false, canModifyMembers: false, canKickMembers: false, canLeave: false };

  const showActions = useMemo(() => {
    if (!myTeam || !currentUser) return false;
    return myTeam.members.some((member) => {
      const isMe = member.userId === currentUser.id;
      const memberIsLeader = member.userId === myTeam.leaderId;
      if (isMe) {
        return canLeave && (!memberIsLeader || myTeam.members.length === 1);
      }
      return canKickMembers;
    });
  }, [myTeam, currentUser, canKickMembers, canLeave]);

  const handleAcceptInvite = async (id: string, teamName: string) => {
    try {
      await apiRequest(`/teams/invitations/${id}/accept`, { method: "POST" });
      message.success(`You have successfully joined team ${teamName}!`);
      window.location.reload();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Failed to accept invitation.");
    }
  };

  const handleDeclineInvite = async (id: string) => {
    try {
      await apiRequest(`/teams/invitations/${id}/reject`, { method: "POST" });
      message.success("Invitation declined.");
      void queryClient.invalidateQueries({ queryKey: ["team-invitations-received"] });
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Failed to decline invitation.");
    }
  };

  // Team creation is now driven by CreateTeamDrawer, which posts to /teams and
  // handles the EventNotPublished branching itself. We just refresh page state
  // on success.

  const handleAddMember = async () => {
    if (!myTeam || !memberCodeToAdd.trim()) return;

    setSubmitting(true);
    try {
      await apiRequest(`/teams/${myTeam.teamId}/invitations`, {
        method: "POST",
        body: JSON.stringify({ studentCodeOrEmail: memberCodeToAdd.trim() }),
      });

      message.success("Invitation sent successfully.");
      setMemberCodeToAdd("");
      setMemberSuggestions([]);
      setShowMemberSuggestions(false);
      reloadTeamData();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not invite member.");
    } finally {
      setSubmitting(false);
    }
  };

  const handleRemoveMember = (member: TeamMember) => {
    if (!myTeam) return;

    const isApprovedTeam = ["Approved", "Active", "Champion"].includes(myTeam.status);

    if (isApprovedTeam) {
      setMemberToKick(member);
      setKickReason("");
      setKickModalOpen(true);
    } else {
      modal.confirm({
        title: "Kick member",
        content: `Are you sure you want to kick ${member.fullName} from the team?`,
        okText: "Kick",
        okButtonProps: { danger: true },
        onOk: async () => {
          try {
            await apiRequest(`/teams/${myTeam.teamId}/members/${member.userId}`, { method: "DELETE" });
            message.success("Member kicked successfully.");
            reloadTeamData();
          } catch (err) {
            message.error(err instanceof Error ? err.message : "Could not kick member.");
          }
        },
      });
    }
  };

  const handleSubmitKickRequest = async () => {
    if (!myTeam || !memberToKick || !kickReason.trim()) return;

    setSubmitting(true);
    try {
      await apiRequest(`/teams/${myTeam.teamId}/members/${memberToKick.userId}/kick-request`, {
        method: "POST",
        body: JSON.stringify({ reason: kickReason.trim() }),
      });
      message.success("Kick request submitted for Judge approval.");
      setKickModalOpen(false);
      setMemberToKick(null);
      setKickReason("");
      reloadTeamData();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not submit kick request.");
    } finally {
      setSubmitting(false);
    }
  };

  const handleUpdateTeam = async () => {
    if (!myTeam || !draftTeamName.trim()) return;

    setSubmitting(true);
    try {
      await apiRequest(`/teams/${myTeam.teamId}`, {
        method: "PUT",
        body: JSON.stringify({ teamName: draftTeamName.trim() }),
      });

      message.success("Team updated successfully.");
      reloadTeamData();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not update team.");
    } finally {
      setSubmitting(false);
    }
  };

  const handleLeaveTeam = () => {
    if (!myTeam) return;
    const isDisband = isLeader;
    modal.confirm({
      title: isDisband ? "Disband team" : "Leave team",
      content: isDisband
        ? "Are you sure you want to disband this team? All members will be removed and the team will be closed."
        : "Are you sure you want to leave this team?",
      okText: isDisband ? "Disband" : "Leave",
      okButtonProps: { danger: true },
      onOk: async () => {
        try {
          await apiRequest(`/teams/${myTeam.teamId}/leave`, { method: "POST" });
          message.success(isDisband ? "Team disbanded successfully." : "You have left the team.");
          reloadTeamData();
        } catch (err) {
          message.error(err instanceof Error ? err.message : "Could not leave team.");
        }
      },
    });
  };

  const handleTransferLeader = async () => {
    if (!myTeam || !newLeaderCodeOrEmail.trim()) return;

    setSubmitting(true);
    try {
      await apiRequest(`/teams/${myTeam.teamId}/transfer-leader`, {
        method: "PUT",
        body: JSON.stringify({ newLeaderStudentCodeOrEmail: newLeaderCodeOrEmail.trim() }),
      });

      message.success("Team leader transferred successfully.");
      setNewLeaderCodeOrEmail("");
      reloadTeamData();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not transfer leader.");
    } finally {
      setSubmitting(false);
    }
  };

  return {
    currentUser, myTeams, myTeam, events, loading, teamsError, submitting,
    createDrawerOpen, setCreateDrawerOpen,
    memberCodeToAdd, draftTeamName, setDraftTeamName,
    newLeaderCodeOrEmail, setNewLeaderCodeOrEmail,
    receivedInvites,
    mentoringTeams, judgingTeams,
    kickModalOpen, setKickModalOpen, memberToKick, setMemberToKick, kickReason, setKickReason,
    memberSuggestions, showMemberSuggestions,
    categories, hasActiveEvents, isLeader, canModifyMembers, canKickMembers, canLeave, showActions,
    loadPage: reloadTeamData,
    handleAcceptInvite, handleDeclineInvite,
    handleMemberInputChange, selectMemberSuggestion,
    handleAddMember, handleRemoveMember, handleSubmitKickRequest,
    handleUpdateTeam, handleLeaveTeam, handleTransferLeader,
  };
}
