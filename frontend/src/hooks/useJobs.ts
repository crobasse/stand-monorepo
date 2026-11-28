import { useQuery } from "@tanstack/react-query";
import { api } from "../lib/axios";
import type { JobsResponse } from "@/types/job";

export function useJobs(page: number, limit: number) {
  const offset = page * limit;
  return useQuery({
    queryKey: ["jobs", page, limit],
    queryFn: async ({ signal }): Promise<JobsResponse> => {
      const { data } = await api.get<JobsResponse>("/jobs", {
        params: { sort: "status", limit, offset },
        signal,
      });

      if (!data || !Array.isArray(data.jobs)) {
        throw new Error("Réponse invalide lors du chargement des jobs.");
      }

      return data;
    },
    refetchInterval: 10_000,
  });
}
