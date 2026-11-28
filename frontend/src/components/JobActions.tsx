import useArchiveJob from "@/hooks/useArchiveJob";
import type { Job } from "@/types/job";

export default function JobActions({
  job,
  onRelancer,
  relancerPending,
}: Readonly<{
  job: Job;
  onRelancer: (id: string) => void;
  relancerPending: boolean;
}>) {
  const { isPending: isArchiving, mutateAsync: archiveJob } = useArchiveJob(
    job.id,
  );

  return (
    <div className="flex gap-2 items-center justify-center p-2">
      <button
        type="button"
        onClick={(e) => {
          e.stopPropagation();
          onRelancer(job.id);
        }}
        disabled={relancerPending}
        className="text-xs px-3 py-1.5 rounded-lg border border-orange-500 text-orange-400 hover:bg-orange-950 disabled:opacity-40 disabled:cursor-not-allowed transition-colors"
      >
        {relancerPending ? "…" : "Relancer"}
      </button>

      <button
        type="button"
        onClick={(e) => {
          e.stopPropagation();
          void archiveJob();
        }}
        disabled={isArchiving || job.status === "archived"}
        className="text-xs px-3 py-1.5 rounded-lg border border-green-700 bg-green-700 text-white hover:bg-green-800 disabled:opacity-40 disabled:cursor-not-allowed transition-colors"
      >
        {isArchiving ? "…" : "Archiver"}
      </button>
    </div>
  );
}
