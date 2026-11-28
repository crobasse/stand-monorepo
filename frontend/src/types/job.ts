export type JobStatus =
  | "printing"
  | "requeued"
  | "queued"
  | "error"
  | "done"
  | "archived";

export const ACTIVE_JOB_STATUSES: ReadonlySet<JobStatus> = new Set([
  "printing",
  "requeued",
  "queued",
]);

export const TERMINAL_JOB_STATUSES: ReadonlySet<JobStatus> = new Set([
  "done",
  "error",
  "archived",
]);

export function isActiveJobStatus(status: JobStatus): boolean {
  return ACTIVE_JOB_STATUSES.has(status);
}

export function isTerminalJobStatus(status: JobStatus): boolean {
  return TERMINAL_JOB_STATUSES.has(status);
}

export function isJobStatus(value: unknown): value is JobStatus {
  return (
    value === "printing" ||
    value === "requeued" ||
    value === "queued" ||
    value === "error" ||
    value === "done" ||
    value === "archived"
  );
}

export interface Job {
  id: string;
  status: JobStatus;
  total: number;
  printed: number;
  retryCount: number;
  createdAt: string;
  updatedAt: string;
  ticketNumber: number;
  error?: string | null;
}

export interface JobsResponse {
  jobs: Job[];
  total: number;
}

export interface JobPhoto {
  photoStorageKey: string;
  copies: number;
  url: string;
  thumbnailUrl?: string | null;
}

export interface JobDetail extends Job {
  photos: JobPhoto[];
}

export interface PostJobResponse {
  jobId: string;
  status: JobStatus;
  createdAt: string;
}

export interface JobSSEEvent {
  jobId: string;
  status: JobStatus;
  printed: number;
  total: number;
  error?: string | null;
}
