import type { TeamDto } from "./teamTypes";
import { selectTeam } from "./useMyTeams";

/** Lets someone who takes part in several events say which team this page is about. */
export default function TeamSelector({ teams, team }: { teams: TeamDto[]; team: TeamDto | null }) {
  if (teams.length < 2 || !team) return null;

  return (
    <div className="form-group" style={{ maxWidth: 520 }}>
      <label className="form-label" htmlFor="selected-team">Event and team</label>
      <select
        id="selected-team"
        className="form-input"
        value={team.teamId}
        onChange={(event) => selectTeam(event.target.value)}
      >
        {teams.map((option) => (
          <option key={option.teamId} value={option.teamId}>
            {option.category.eventName} – {option.teamName} ({option.eventStatus})
          </option>
        ))}
      </select>
    </div>
  );
}
