"use client";
import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { AlertCircle, CheckCircle, RefreshCw, Users } from "lucide-react";
import { App } from "antd";
import { apiRequest, fetchCurrentUser, apiDownload } from "@/lib/api";
import TeamSelector from "@/components/team/TeamSelector";
import type { TeamDto } from "@/components/team/teamTypes";
import { useMyTeams } from "@/components/team/useMyTeams";
import FinalResultsBanner from "./FinalResultsBanner";
import EvaluationFeedbackPanel, { type EvaluationDto } from "./EvaluationFeedbackPanel";
import RoundInfoPanel from "./RoundInfoPanel";
import SubmissionForm, { type SubmissionFormState, isValidGithubUrl } from "./SubmissionForm";

type SubmissionDto = {
  submissionId: string;
  repositoryUrl?: string | null;
  demoUrl?: string | null;
  slideUrl?: string | null;
  round: {
    roundId: string;
    roundName: string;
  };
  evaluation?: EvaluationDto | null;
};

function LoadingState() {
  return (
    <div className="empty-state">
      <span className="spinner" />
      <div className="empty-title">Loading submission</div>
    </div>
  );
}

function ErrorState({ message, onRetry }: { message: string; onRetry: () => void }) {
  return (
    <div className="empty-state">
      <AlertCircle size={48} className="empty-icon" />
      <div className="empty-title">Submission is not ready</div>
      <div className="empty-desc">{message}</div>
      <button className="btn btn-secondary" onClick={onRetry}>
        <RefreshCw size={15} /> Retry
      </button>
    </div>
  );
}

const isOver = (team: TeamDto) => team.eventStatus === "Completed" || team.eventStatus === "Cancelled";

export default function SubmissionsView() {
  // Teams wait here for the event to start or the next round, so the page keeps itself up to date.
  const { teams, team, isLoading, error, refetch } = useMyTeams({
    refetchInterval: ({ state }) => (state.data?.every(isOver) ? false : 5000),
  });

  if (isLoading) return <LoadingState />;
  if (!team && error) return <ErrorState message={error.message} onRetry={() => refetch()} />;
  if (!team) {
    return (
      <div className="empty-state">
        <Users size={48} className="empty-icon" />
        <div className="empty-title">You are not in a team</div>
        <div className="empty-desc">Create or join a team before submitting a project.</div>
      </div>
    );
  }

  return (
    <>
      <TeamSelector teams={teams} team={team} />
      {/* A new form for each team and round, so that links typed for one never reach another. */}
      <TeamSubmission key={`${team.teamId}:${team.currentRound?.roundId}`} team={team} />
    </>
  );
}

function TeamSubmission({ team }: { team: TeamDto }) {
  const { message } = App.useApp();
  const [form, setForm] = useState<SubmissionFormState>({
    repositoryUrl: "",
    demoUrl: "",
    slideUrl: "",
    videoUrl: "",
    description: "",
    consent: false,
  });
  const [submitting, setSubmitting] = useState(false);

  const {
    data,
    isLoading: loading,
    error,
    refetch: loadSubmission,
  } = useQuery({
    queryKey: ["team-submission", team.teamId, team.currentRound?.roundId],
    queryFn: async () => {
      const [user, submissions] = await Promise.all([
        fetchCurrentUser(),
        team.currentRound ? apiRequest<SubmissionDto[]>(`/submissions/team/${team.teamId}`) : [],
      ]);
      return { user, submission: submissions.find((item) => item.round.roundId === team.currentRound?.roundId) ?? null };
    },
  });

  const currentUserId = data?.user.id ?? "";
  const isSubmitted = Boolean(data?.submission);
  const evaluation = data?.submission?.evaluation?.isScored ? data.submission.evaluation : null;

  const isApproved = team.status === "Approved" || team.status === "Active" || team.status === "Champion";

  // Prefill the editable form from the loaded submission (re-seeds after refetch,
  // e.g. once a new submission lands).
  const submission = data?.submission;
  const [seededFrom, setSeededFrom] = useState<SubmissionDto | null>(null);
  if (submission && submission !== seededFrom) {
    setSeededFrom(submission);
    setForm((current) => ({
      ...current,
      repositoryUrl: submission.repositoryUrl ?? "",
      demoUrl: submission.demoUrl ?? "",
      slideUrl: submission.slideUrl ?? "",
      videoUrl: "",
    }));
  }

  const handleDownloadPrompt = async () => {
    if (!team.promptDocumentId) return;
    try {
      const blob = await apiDownload(`/Documents/${team.promptDocumentId}/download`);
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = team.promptFileName || "prompt";
      document.body.appendChild(a);
      a.click();
      document.body.removeChild(a);
      URL.revokeObjectURL(url);
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Download failed.");
    }
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();

    if (!team.currentRound) {
      message.error("Your team has no active round to submit for.");
      return;
    }

    if (team.leaderId !== currentUserId) {
      message.error("Only the team leader can submit the project.");
      return;
    }

    if (!form.repositoryUrl || !form.slideUrl) {
      message.error("GitHub repository and slide/report links are required.");
      return;
    }

    const cleanRepo = form.repositoryUrl.trim();
    if (!isValidGithubUrl(cleanRepo)) {
      message.error("GitHub Repository URL must be a valid GitHub repository link (e.g., https://github.com/username/repository). YouTube or other external platforms are not permitted.");
      return;
    }

    const cleanSlide = form.slideUrl.trim().toLowerCase();
    const isSlideValid =
      cleanSlide.includes("canva.com") ||
      cleanSlide.endsWith(".pptx") ||
      cleanSlide.includes(".pptx?") ||
      cleanSlide.endsWith(".ppt") ||
      cleanSlide.includes(".ppt?") ||
      cleanSlide.includes("docs.google.com") ||
      cleanSlide.includes("drive.google.com") ||
      cleanSlide.endsWith(".pdf") ||
      cleanSlide.includes(".pdf?") ||
      cleanSlide.includes("onedrive.live.com") ||
      cleanSlide.includes("sharepoint.com") ||
      cleanSlide.includes("powerpoint");

    if (!isSlideValid) {
      message.error("Presentation / Report URL must be a Canva design, PowerPoint (.pptx / OneDrive) shared link, Google Slides / Drive, or PDF document.");
      return;
    }

    if (!form.consent) {
      message.error("You must agree to the Team Consent and Hackathon Rules.");
      return;
    }

    setSubmitting(true);
    try {
      await apiRequest("/submissions", {
        method: "POST",
        body: JSON.stringify({
          TeamId: team.teamId,
          RoundId: team.currentRound.roundId,
          RepositoryUrl: form.repositoryUrl.trim(),
          DemoUrl: (form.demoUrl || form.videoUrl).trim() || null,
          SlideUrl: form.slideUrl.trim(),
        }),
      });

      message.success("Project submitted successfully.");
      await loadSubmission();
    } catch (err) {
      message.error(err instanceof Error ? err.message : "Could not submit project.");
    } finally {
      setSubmitting(false);
    }
  };

  if (loading) return <LoadingState />;
  if (error) return <ErrorState message={error.message} onRetry={() => loadSubmission()} />;

  return (
    <div style={{ maxWidth: 800 }}>
      <div className="page-header">
        <div>
          <h1 className="page-title">Project Submission</h1>
        </div>
        {isSubmitted && <span className="badge badge-success"><CheckCircle size={14} style={{ marginRight: 4 }} /> Submitted</span>}
      </div>

      <FinalResultsBanner finalRank={team.finalRank} finalPrize={team.finalPrize} />

      {evaluation && <EvaluationFeedbackPanel evaluation={evaluation} />}

      <div className="glass-card">
        <RoundInfoPanel
          eventName={team.category.eventName}
          currentRound={team.currentRound}
          promptDocumentId={team.promptDocumentId}
          promptFileName={team.promptFileName}
          eventStatus={team.eventStatus}
          isApproved={isApproved}
          onDownloadPrompt={handleDownloadPrompt}
        />

        <SubmissionForm
          form={form}
          setForm={setForm}
          onSubmit={handleSubmit}
          submitting={submitting}
          isSubmitted={isSubmitted}
          isApproved={isApproved}
          teamStatus={team.status}
          eventStatus={team.eventStatus}
          isLeader={team.leaderId === currentUserId}
          submissionDeadline={team.currentRound?.submissionDeadline}
        />
      </div>
    </div>
  );
}
