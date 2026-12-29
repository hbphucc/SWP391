import { AlertCircle, Clock, Pencil, Save, Trash2 } from "lucide-react";
import { apiUpload } from "@/lib/api";
import DateTimePickerField from "./DateTimePickerField";
import { toDisplayDate } from "./eventFormHelpers";
import type { EventDto, RoundDto } from "./useAdminEventsData";

interface RoundEditFormState {
  roundName: string;
  deadline: string;
  roundOrder: string;
  maxTeamsAdvancing: string;
  passThreshold: string;
  isCalibration: boolean;
  promptDocumentId: string | null;
  promptFileName: string | null;
}

interface EventRoundsTabProps {
  selectedEvent: EventDto;
  editingRoundId: string;
  roundEditForm: RoundEditFormState;
  setRoundEditForm: (updater: (cur: RoundEditFormState) => RoundEditFormState) => void;
  saving: boolean;
  deletingRoundId: string;
  advancingId: string;
  loading: boolean;
  onBeginEditRound: (round: RoundDto) => void;
  onUpdateRound: (round: RoundDto) => void;
  onDeleteRound: (round: RoundDto) => void;
  onAdvanceRound: (round: RoundDto, isFinal: boolean) => void;
  onCancelEditRound: () => void;
  onUploadError: (message: string) => void;
  onUploadSuccess: (message: string) => void;
}

export default function EventRoundsTab({
  selectedEvent,
  editingRoundId,
  roundEditForm,
  setRoundEditForm,
  saving,
  deletingRoundId,
  advancingId,
  loading,
  onBeginEditRound,
  onUpdateRound,
  onDeleteRound,
  onAdvanceRound,
  onCancelEditRound,
  onUploadError,
  onUploadSuccess,
}: EventRoundsTabProps) {
  // Closing this one ends the competition. A practice round never does.
  const finalRoundId = selectedEvent.rounds.filter((round) => !round.isCalibration).at(-1)?.roundId;

  const isEventOver = selectedEvent.status === "Completed" || selectedEvent.status === "Cancelled";

  return (
    <div>
      {selectedEvent.rounds.length === 0 && (
        <div className="empty-state">
          <Clock size={40} className="empty-icon" />
          <div className="empty-title">No rounds configured</div>
        </div>
      )}

      {selectedEvent.rounds.map((round, index) => (
        <div
          key={round.roundId}
          style={{
            marginBottom: "1rem",
            background: "var(--color-surface-2)",
            padding: "1rem",
            borderRadius: "var(--radius-md)",
            border: "1px solid var(--color-border-2)",
          }}
        >
          <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: "1rem", flexWrap: "wrap" }}>
            <div>
              <div style={{ fontWeight: 650, color: "var(--color-text)" }}>
                Round {index + 1}: {round.roundName} {round.isCalibration && "(Practice)"}
              </div>
              <div style={{ fontSize: "0.8rem", color: "var(--color-text-3)", marginTop: "0.25rem" }}>
                Deadline: {toDisplayDate(round.submissionDeadline)}
                {!round.isCalibration && ` | Top ${round.maxTeamsAdvancing} advance | Pass ${round.passThreshold ?? "default"}`}
                {round.promptFileName && (
                  <span style={{ marginLeft: "1rem", color: "var(--color-primary)", fontWeight: 500 }}>
                    Prompt: {round.promptFileName}
                  </span>
                )}
              </div>
              {round.hasSubmissions && (
                <span className="badge badge-neutral" style={{ marginTop: "0.5rem" }}>Has submissions | deadline only</span>
              )}
              {round.isCompleted && (
                <span className="badge badge-success" style={{ marginTop: "0.5rem", marginLeft: round.hasSubmissions ? "0.5rem" : "0" }}>✓ Concluded & Scores Revealed</span>
              )}
            </div>
            <div style={{ display: "flex", gap: "0.5rem", flexWrap: "wrap" }}>
              <button className="btn btn-secondary btn-sm" onClick={() => onBeginEditRound(round)} disabled={isEventOver || round.isCompleted || saving || deletingRoundId !== ""}>
                <Pencil size={13} /> Edit Round
              </button>
              <button className="btn btn-danger btn-sm" onClick={() => onDeleteRound(round)} disabled={isEventOver || round.isCompleted || round.hasSubmissions || saving || deletingRoundId !== ""}>
                {deletingRoundId === round.roundId ? <span className="spinner" /> : <><Trash2 size={13} /> Delete Round</>}
              </button>
              <button
                className="btn btn-secondary btn-sm"
                onClick={() => onAdvanceRound(round, round.roundId === finalRoundId)}
                disabled={round.isCompleted || advancingId !== "" || loading || saving || deletingRoundId !== "" || selectedEvent.status !== "Ongoing"}
              >
                {advancingId === round.roundId
                  ? <span className="spinner" />
                  : round.isCompleted || selectedEvent.status === "Completed"
                    ? "Completed"
                    : round.isCalibration
                      ? "End Practice Round"
                      : round.roundId === finalRoundId
                        ? "End Competition & Reveal Scores"
                        : "End Round & Reveal Scores"}
              </button>
            </div>
          </div>

          {editingRoundId === round.roundId && (
            <div style={{ borderTop: "1px solid var(--color-border)", marginTop: "1rem", paddingTop: "1rem" }}>
              <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(180px, 1fr))", gap: "1rem" }}>
                <div className="form-group">
                  <label className="form-label">Round Name</label>
                  <input
                    className="form-input"
                    value={roundEditForm.roundName}
                    onChange={(event) => setRoundEditForm((cur) => ({ ...cur, roundName: event.target.value }))}
                    disabled={saving || round.hasSubmissions}
                  />
                </div>
                <div className="form-group">
                  <label className="form-label">Submission Deadline</label>
                  <DateTimePickerField
                    value={roundEditForm.deadline}
                    onChange={(value) => setRoundEditForm((cur) => ({ ...cur, deadline: value }))}
                    disabled={saving}
                  />
                </div>
                <div className="form-group">
                  <label className="form-label">Round Order</label>
                  <input
                    type="number"
                    min={1}
                    className="form-input"
                    value={roundEditForm.roundOrder}
                    onChange={(event) => setRoundEditForm((cur) => ({ ...cur, roundOrder: event.target.value }))}
                    disabled={saving || round.hasSubmissions}
                  />
                </div>
                <div className="form-group">
                  <label className="form-label">Top N Teams</label>
                  <input
                    type="number"
                    min={0}
                    className="form-input"
                    value={roundEditForm.maxTeamsAdvancing}
                    onChange={(event) => setRoundEditForm((cur) => ({ ...cur, maxTeamsAdvancing: event.target.value }))}
                    disabled={saving || round.hasSubmissions}
                  />
                </div>
                <div className="form-group">
                  <label className="form-label">Pass Threshold</label>
                  <input
                    type="number"
                    min={0}
                    max={100}
                    step="0.1"
                    className="form-input"
                    placeholder="Default 40"
                    value={roundEditForm.passThreshold}
                    onChange={(event) => setRoundEditForm((cur) => ({ ...cur, passThreshold: event.target.value }))}
                    disabled={saving || round.hasSubmissions}
                  />
                </div>
              </div>

              <div className="form-group" style={{ marginTop: "1rem" }}>
                <label className="form-label" style={{ display: "flex", alignItems: "center", gap: "0.5rem" }}>
                  <input
                    type="checkbox"
                    checked={roundEditForm.isCalibration}
                    onChange={(event) =>
                      setRoundEditForm((cur) => ({ ...cur, isCalibration: event.target.checked }))
                    }
                    disabled={saving || round.hasSubmissions}
                  />
                  Calibration round (practice)
                </label>
                <small style={{ color: "var(--color-text-3)" }}>
                  Judges score a sample submission to compare how they mark. Scores here never
                  advance or eliminate a team, and are left out of the final average.
                </small>
              </div>

              <div className="form-group" style={{ marginTop: "1rem" }}>
                <label className="form-label">Round Prompt Document (Optional)</label>
                <div style={{ display: "flex", alignItems: "center", gap: "1rem", minHeight: 40 }}>
                  <input
                    type="file"
                    id={`edit-round-prompt-${round.roundId}`}
                    style={{ display: "none" }}
                    onChange={async (event) => {
                      const file = event.target.files?.[0];
                      if (file) {
                        try {
                          const fd = new FormData();
                          fd.append("file", file);
                          const res = await apiUpload<{ documentId: string; fileName: string }>("/Documents", fd);
                          setRoundEditForm((cur) => ({
                            ...cur,
                            promptDocumentId: res.documentId,
                            promptFileName: res.fileName,
                          }));
                          onUploadSuccess("Round prompt document uploaded successfully!");
                        } catch (err) {
                          onUploadError(err instanceof Error ? err.message : "Upload failed.");
                        }
                      }
                    }}
                  />
                  <button
                    type="button"
                    className="btn btn-secondary"
                    disabled={saving || round.hasSubmissions}
                    onClick={() => document.getElementById(`edit-round-prompt-${round.roundId}`)?.click()}
                  >
                    Choose File
                  </button>
                  {roundEditForm.promptFileName ? (
                    <div style={{ display: "flex", alignItems: "center", gap: "0.5rem" }}>
                      <span style={{ fontSize: "0.9rem", fontWeight: 500 }}>{roundEditForm.promptFileName}</span>
                      <button
                        type="button"
                        className="btn btn-danger btn-icon btn-sm"
                        style={{ padding: "0.2rem" }}
                        disabled={saving || round.hasSubmissions}
                        onClick={() => setRoundEditForm((cur) => ({ ...cur, promptDocumentId: null, promptFileName: null }))}
                      >
                        <Trash2 size={13} />
                      </button>
                    </div>
                  ) : (
                    <span style={{ fontSize: "0.85rem", color: "var(--color-text-3)" }}>No prompt document uploaded</span>
                  )}
                </div>
              </div>
              {round.hasSubmissions && (
                <p className="form-hint" style={{ marginTop: "0.75rem" }}>This round already has submissions, so only its deadline can be changed.</p>
              )}
              <div style={{ display: "flex", justifyContent: "flex-end", gap: "0.6rem", marginTop: "1rem" }}>
                <button className="btn btn-ghost btn-sm" onClick={onCancelEditRound} disabled={saving}>Cancel</button>
                <button className="btn btn-primary btn-sm" onClick={() => onUpdateRound(round)} disabled={saving}>
                  {saving ? <span className="spinner" /> : <><Save size={13} /> Save Round</>}
                </button>
              </div>
            </div>
          )}
        </div>
      ))}

      <div style={{ fontSize: "0.85rem", color: "var(--color-text-3)", marginTop: "0.5rem", display: "flex", alignItems: "center", gap: "0.4rem" }}>
        <AlertCircle size={14} style={{ color: "var(--color-warning)" }} />
        Teams will be locked out of submissions past these deadlines.
      </div>
    </div>
  );
}
