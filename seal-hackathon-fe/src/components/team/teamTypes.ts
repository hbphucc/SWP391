export type TeamMember = {
  userId: string;
  fullName: string;
  email: string;
  studentCode?: string | null;
  role?: string;
  isKickPending?: boolean;
};

export type TeamDto = {
  teamId: string;
  teamName: string;
  status: string;
  leaderId: string;
  category: {
    categoryId: string;
    categoryName: string;
    eventId?: string;
    eventName?: string;
  };
  promptDocumentId?: string | null;
  promptFileName?: string | null;
  eventStatus?: string | null;
  finalRank?: number | null;
  finalPrize?: string | null;
  currentRound: {
    roundId: string;
    roundName: string;
    submissionDeadline?: string | null;
  } | null;
  members: TeamMember[];
  mentor?: {
    id: string;
    fullName: string;
    email: string;
    schoolName?: string | null;
  } | null;
  mentorNotes?: string | null;
  pendingMentorInvite?: {
    assignmentId: string;
    mentorName: string;
    invitedAt: string;
  } | null;
  judge?: {
    id: string;
    fullName: string;
    email: string;
  } | null;
};

/**
 * What the user can do with a team now. The backend decides (docs/BUSINESS_RULES.md);
 * this only keeps buttons away that it would refuse.
 */
export function teamPermissions(team: TeamDto, userId: string | undefined) {
  const isLeader = team.leaderId === userId;
  const isOver = team.eventStatus === "Completed" || team.eventStatus === "Cancelled";
  const isPending = team.status === "Pending" && !isOver;
  const isCompeting = (team.status === "Approved" || team.status === "Active") && !isOver;
  const canStillGo = isPending || (team.status === "Rejected" && !isOver);

  return {
    isLeader,
    canModifyMembers: isLeader && isPending,
    // An approved team keeps at least 3 members.
    canKickMembers: isLeader && (isPending || (isCompeting && team.members.length > 3)),
    canLeave: canStillGo || (!isLeader && isCompeting && team.eventStatus !== "Ongoing"),
  };
}

export type EventDto = {
  eventId: string;
  eventName: string;
  registrationEndDate: string;
  categories: {
    categoryId: string;
    categoryName: string;
    teamCount: number;
  }[];
};

export type InvitationResponse = {
  id: string;
  teamId: string;
  teamName: string;
  /** Someone asking to join the team, rather than the team inviting them. */
  isJoinRequest: boolean;
  inviterUserId: string;
  inviterUserName: string;
  inviteeUserId: string;
  inviteeUserName: string;
  status: string;
  message?: string;
  createdAt: string;
};

export type MemberSuggestion = {
  id: string;
  fullName: string;
  studentCode: string | null;
  schoolName: string | null;
};
