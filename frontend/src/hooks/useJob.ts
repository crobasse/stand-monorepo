import { useQuery } from "@tanstack/react-query";
import { api } from "../lib/axios";
import type { JobDetail } from "@/types/job";

export function useJob(jobId: string) {
  return useQuery({
    queryKey: ["job", jobId],
    queryFn: async ({ signal }): Promise<JobDetail> => {
      const { data } = await api.get<JobDetail>(
        `/jobs/${encodeURIComponent(jobId)}`,
        { signal },
      );

      if (!data || !Array.isArray(data.photos)) {
        throw new Error("Réponse invalide pour le détail du job.");
      }

      return data;
    },
    staleTime: 30_000,
  });
}
