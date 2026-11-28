import { useCallback, useMemo, useState } from "react";
import { useJobs } from "../hooks/useJobs";
import { useJobSSE } from "../hooks/useJobSSE";
import { useRelancer } from "../hooks/useRelancer";
import JobRow from "../components/JobRow";
import {
  isActiveJobStatus,
  isTerminalJobStatus,
  type Job,
} from "@/types/job";

const LIMIT_OPTIONS = [10, 25, 50];

export default function Jobs() {
  const [page, setPage] = useState(0);
  const [limit, setLimit] = useState(10);

  const { data, status, refetch } = useJobs(page, limit);

  // Optimistic local jobs newly created via Relancer until server refetch includes them
  const [optimisticJobs, setOptimisticJobs] = useState<Record<string, Job>>({});
  const [extraSSEIds, setExtraSSEIds] = useState<string[]>([]);

  const serverJobs = useMemo(() => data?.jobs ?? [], [data]);
  const serverJobIds = useMemo(
    () => new Set(serverJobs.map((j) => j.id)),
    [serverJobs],
  );

  // Preserve backend sort=status order (printing -> requeued -> queued -> error -> done, then createdAt DESC)
  const jobs: Job[] = useMemo(() => {
    const pendingOptimistic =
      page === 0
        ? Object.values(optimisticJobs).filter((j) => !serverJobIds.has(j.id))
        : [];
    return [...pendingOptimistic, ...serverJobs];
  }, [page, optimisticJobs, serverJobs, serverJobIds]);

  // Subscribe SSE on all active jobs (queued, requeued, printing)
  const activeJobIds = useMemo(
    () => jobs.filter((j) => isActiveJobStatus(j.status)).map((j) => j.id),
    [jobs],
  );

  // Drop extra SSE ids once they are present on the server with a terminal status
  const activeExtraSSEIds = useMemo(() => {
    const terminalServerIds = new Set(
      serverJobs.filter((j) => isTerminalJobStatus(j.status)).map((j) => j.id),
    );
    return extraSSEIds.filter((id) => !terminalServerIds.has(id));
  }, [extraSSEIds, serverJobs]);

  const allSSEIds = useMemo(
    () => [...new Set([...activeJobIds, ...activeExtraSSEIds])],
    [activeJobIds, activeExtraSSEIds],
  );

  const sseOverrides = useJobSSE(allSSEIds);

  // Merge SSE real-time updates without breaking backend status-priority ordering
  const mergedJobs: Job[] = useMemo(() => {
    return jobs.map((j) =>
      sseOverrides[j.id] ? { ...j, ...sseOverrides[j.id] } : j,
    );
  }, [jobs, sseOverrides]);

  const handleNewJob = useCallback(
    (oldId: string, newJob: Job) => {
      setOptimisticJobs((prev) => {
        const next = { ...prev };
        delete next[oldId];
        return { ...next, [newJob.id]: newJob };
      });
      void refetch();
    },
    [refetch],
  );

  const handleNewActiveId = useCallback((id: string) => {
    setExtraSSEIds((prev) => (prev.includes(id) ? prev : [...prev, id]));
  }, []);

  const { relancer, pending: relancerPending } = useRelancer(
    handleNewJob,
    handleNewActiveId,
  );

  const totalPages = data ? Math.ceil(data.total / limit) : 0;

  const buttonClass = (isDisabled: boolean) =>
    `${
      isDisabled
        ? "border border-border text-muted-foreground"
        : "border border-foreground text-foreground hover:bg-muted"
    } px-3 py-1.5 rounded-lg disabled:opacity-40 disabled:cursor-not-allowed transition-colors`;

  return (
    <main className="p-6 max-w-5xl w-full mx-auto">
      <div className="flex items-center justify-between mb-4">
        <h1 className="text-xl font-semibold">Impressions</h1>

        <div className="flex items-center gap-2 text-sm text-muted-foreground">
          <span>Par page :</span>
          {LIMIT_OPTIONS.map((n) => (
            <button
              key={n}
              type="button"
              onClick={() => {
                setLimit(n);
                setPage(0);
              }}
              className={`w-9 h-8 rounded-lg text-sm transition-colors ${
                limit === n
                  ? "text-stone-900 bg-stone-100 font-medium"
                  : "text-stone-400 hover:bg-stone-800 hover:text-stone-100"
              }`}
            >
              {n}
            </button>
          ))}
        </div>
      </div>

      {status === "pending" && (
        <div className="space-y-2">
          {Array.from({ length: 6 }).map((_, i) => (
            <div key={i} className="h-12 rounded-lg bg-muted animate-pulse" />
          ))}
        </div>
      )}

      {status === "error" && (
        <div className="flex flex-col items-center gap-3 py-8">
          <p className="text-red-400 text-sm">
            Erreur lors du chargement des jobs.
          </p>
          <button
            type="button"
            onClick={() => void refetch()}
            className="px-4 py-2 rounded-lg text-sm font-medium bg-blue-600 text-white hover:bg-blue-700 transition-colors"
          >
            Réessayer
          </button>
        </div>
      )}

      {status === "success" && (
        <>
          {mergedJobs.length === 0 ? (
            <p className="text-muted-foreground text-sm mt-12 text-center">
              Aucun job pour l&apos;instant.
            </p>
          ) : (
            <div className="border border-border rounded-xl overflow-hidden">
              <table className="w-full">
                <thead className="text-xs text-muted-foreground uppercase tracking-wide border-b border-border">
                  <tr>
                    <th className="px-4 py-3 font-medium">Ticket</th>
                    <th className="px-4 py-3 font-medium">Statut</th>
                    <th className="px-4 py-3 font-medium">Créé le</th>
                    <th className="px-4 py-3 font-medium">Progression</th>
                  </tr>
                </thead>
                <tbody>
                  {mergedJobs.map((job) => (
                    <JobRow
                      key={job.id}
                      job={job}
                      onRelancer={relancer}
                      relancerPending={relancerPending.has(job.id)}
                    />
                  ))}
                </tbody>
              </table>
            </div>
          )}

          {/* Pagination */}
          {totalPages > 1 && (
            <div className="flex items-center justify-between mt-4 text-sm text-muted-foreground">
              <span>
                Page {page + 1} sur {totalPages} — {data?.total} jobs
              </span>
              <div className="flex gap-2">
                <button
                  type="button"
                  onClick={() => setPage((p) => Math.max(0, p - 1))}
                  disabled={page === 0}
                  className={buttonClass(page === 0)}
                >
                  Précédent
                </button>
                <button
                  type="button"
                  onClick={() =>
                    setPage((p) => Math.min(totalPages - 1, p + 1))
                  }
                  disabled={page >= totalPages - 1}
                  className={buttonClass(page >= totalPages - 1)}
                >
                  Suivant
                </button>
              </div>
            </div>
          )}
        </>
      )}
    </main>
  );
}
