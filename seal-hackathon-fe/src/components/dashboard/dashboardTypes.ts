export type ActivityItem = {
  title: string;
  message: string;
  time: string;
  type: string;
};

export type DeadlineItem = {
  event: string;
  task: string;
  date: string;
  urgent: boolean;
};

export type DashboardMetrics = {
  activeEvents: number;
  totalEvents: number;
  totalTeams: number;
  totalTracks: number;
  upcomingEvent: string;
};

export type MappedEvent = {
  id: string;
  name: string;
  status: string;
  currentRound?: string;
  teamsCount: number;
  tracksCount: number;
  endDate: string;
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
