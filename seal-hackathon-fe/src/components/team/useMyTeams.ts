import { useState, useSyncExternalStore } from "react";
import { useQuery, type UseQueryOptions } from "@tanstack/react-query";
import { apiRequest } from "@/lib/api";
import type { TeamDto } from "./teamTypes";

const STORAGE_KEY = "seal_selected_team";
const listeners = new Set<() => void>();

function subscribe(listener: () => void) {
  listeners.add(listener);
  window.addEventListener("storage", listener);
  return () => {
    listeners.delete(listener);
    window.removeEventListener("storage", listener);
  };
}

/** Remembers which team the user works with, for every page and after a reload. */
export function selectTeam(teamId: string) {
  localStorage.setItem(STORAGE_KEY, teamId);
  listeners.forEach((listener) => listener());
}

/**
 * The user's teams, one per event, and the one they work with now. The backend puts
 * running events first, so without a choice that is the team they most likely need. That
 * order changes when an event starts, so a page keeps the team it already shows.
 */
export function useMyTeams(options: Pick<UseQueryOptions<TeamDto[]>, "enabled" | "refetchInterval"> = {}) {
  const query = useQuery({
    queryKey: ["my-teams"],
    queryFn: () => apiRequest<TeamDto[]>("/teams/mine"),
    ...options,
  });
  const chosenId = useSyncExternalStore(subscribe, () => localStorage.getItem(STORAGE_KEY), () => null);
  const [shownId, setShownId] = useState<string | null>(null);
  const teams = query.data ?? [];
  const byId = (id: string | null) => teams.find((team) => team.teamId === id);
  const team = byId(chosenId) ?? byId(shownId) ?? teams[0] ?? null;
  if (team && team.teamId !== shownId) setShownId(team.teamId);

  return { ...query, teams, team };
}
