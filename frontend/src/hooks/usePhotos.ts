import { useInfiniteQuery } from "@tanstack/react-query";
import { fetchPhotosCompat } from "../lib/axios";

export const BATCH_SIZE = 20;

export interface Photo {
  key: string;
  url: string;
}

export interface PhotosResponse {
  photos: Photo[];
  total: number;
}

export async function fetchPhotos(
  offset: number,
  signal?: AbortSignal,
): Promise<PhotosResponse> {
  return fetchPhotosCompat(offset, BATCH_SIZE, signal);
}

export function useInfinitePhotos() {
  return useInfiniteQuery({
    queryKey: ["photos"],
    queryFn: ({ pageParam = 0, signal }) =>
      fetchPhotos(pageParam as number, signal),
    initialPageParam: 0 as number,
    getNextPageParam: (lastPage, allPages) => {
      const loaded = allPages.reduce((sum, p) => sum + p.photos.length, 0);
      return loaded < lastPage.total ? loaded : undefined;
    },
    staleTime: 25 * 60 * 1000,
    refetchOnWindowFocus: false,
  });
}
