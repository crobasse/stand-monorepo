import { useEffect, useRef, useCallback, useMemo, useState } from "react";
import axios from "axios";
import { useInfinitePhotos, fetchPhotos, type Photo } from "../hooks/usePhotos";
import { getNumberEnv } from "../lib/axios";
import PhotoCard from "../components/PhotoCard";
import PhotoModal from "../components/PhotoModal";
import TicketSidebar from "../components/TicketSidebar";
import { useTicket } from "../context/ticket/TicketProvider";

const DEFAULT_REFRESH_INTERVAL_MS = 10_000;

function dedup(photos: Photo[]): Photo[] {
  const seen = new Set<string>();
  return photos.filter((p) => {
    if (seen.has(p.key)) return false;
    seen.add(p.key);
    return true;
  });
}

export default function Gallery() {
  const {
    data,
    fetchNextPage,
    hasNextPage,
    isFetchingNextPage,
    status,
    refetch,
  } = useInfinitePhotos();
  const { getQty } = useTicket();

  const [topPhotos, setTopPhotos] = useState<Photo[]>([]);

  const scrollPages = useMemo(
    () => data?.pages.flatMap((p) => p.photos) ?? [],
    [data],
  );

  const allPhotos = useMemo(
    () => dedup([...topPhotos, ...scrollPages]),
    [topPhotos, scrollPages],
  );

  const [modalPhotoKey, setModalPhotoKey] = useState<string | null>(null);
  const modalIndex = useMemo(
    () =>
      modalPhotoKey
        ? allPhotos.findIndex((p) => p.key === modalPhotoKey)
        : -1,
    [allPhotos, modalPhotoKey],
  );

  // Keep latest known keys in a ref so the polling interval is never torn down on re-render.
  const knownKeysRef = useRef<Set<string>>(new Set());
  useEffect(() => {
    knownKeysRef.current = new Set(allPhotos.map((p) => p.key));
  }, [allPhotos]);

  const refreshIntervalMs = getNumberEnv(
    "VITE_PHOTO_REFRESH_INTERVAL",
    DEFAULT_REFRESH_INTERVAL_MS,
    1_000,
  );

  useEffect(() => {
    let inFlight = false;
    let controller: AbortController | null = null;

    const poll = async () => {
      if (inFlight) return;
      inFlight = true;
      controller = new AbortController();
      try {
        const fresh = await fetchPhotos(0, controller.signal);
        const newOnes = fresh.photos.filter(
          (p) => !knownKeysRef.current.has(p.key),
        );
        if (newOnes.length > 0) {
          setTopPhotos((prev) => dedup([...newOnes, ...prev]));
        }
      } catch (error) {
        if (!axios.isCancel(error)) {
          console.warn("Background photo refresh failed", error);
        }
      } finally {
        inFlight = false;
        controller = null;
      }
    };

    const interval = window.setInterval(() => {
      void poll();
    }, refreshIntervalMs);

    return () => {
      window.clearInterval(interval);
      controller?.abort();
    };
  }, [refreshIntervalMs]);

  const observer = useRef<IntersectionObserver | null>(null);
  const handleSentinel = useCallback(
    (node: HTMLDivElement | null) => {
      if (observer.current) observer.current.disconnect();
      if (!node) return;
      observer.current = new IntersectionObserver(
        (entries) => {
          if (entries[0]?.isIntersecting && hasNextPage && !isFetchingNextPage) {
            void fetchNextPage();
          }
        },
        { rootMargin: "200px" },
      );
      observer.current.observe(node);
    },
    [hasNextPage, isFetchingNextPage, fetchNextPage],
  );

  useEffect(() => {
    return () => {
      observer.current?.disconnect();
    };
  }, []);

  if (status === "pending") {
    return (
      <div className="flex h-[calc(100vh-48px)]">
        <main className="flex-1 overflow-y-auto p-4">
          <div
            aria-label="Chargement des photos"
            className="grid grid-cols-3 md:grid-cols-4 gap-3"
          >
            {Array.from({ length: 12 }).map((_, i) => (
              <div
                key={i}
                className="aspect-square rounded-lg bg-muted animate-pulse"
              />
            ))}
          </div>
        </main>
        <TicketSidebar photos={[]} onClick={setModalPhotoKey} />
      </div>
    );
  }

  if (status === "error") {
    return (
      <div className="flex flex-col items-center justify-center gap-4 h-[calc(100vh-48px)] p-6">
        <p className="text-red-400">
          Une erreur est survenue lors du chargement des photos.
        </p>
        <button
          type="button"
          onClick={() => void refetch()}
          className="px-4 py-2 rounded-lg text-sm font-medium bg-blue-600 text-white hover:bg-blue-700 transition-colors"
        >
          Réessayer
        </button>
      </div>
    );
  }

  return (
    <div className="flex h-[calc(100vh-48px)]">
      <main className="flex-1 overflow-y-auto p-4">
        {allPhotos.length === 0 ? (
          <div className="flex flex-col items-center justify-center h-full text-muted-foreground text-sm">
            Aucune photo disponible pour le moment. Les nouvelles prises de vue
            apparaîtront automatiquement.
          </div>
        ) : (
          <>
            <div className="grid grid-cols-3 md:grid-cols-4 gap-3">
              {allPhotos.map((photo) => (
                <PhotoCard
                  key={photo.key}
                  photo={photo}
                  qty={getQty(photo.key)}
                  onClick={() => setModalPhotoKey(photo.key)}
                />
              ))}
            </div>
            <div
              ref={handleSentinel}
              className="h-10 mt-4 flex items-center justify-center"
            >
              {isFetchingNextPage && (
                <span className="text-stone-400 text-sm animate-pulse">
                  Chargement des photos…
                </span>
              )}
              {!hasNextPage && (
                <span className="text-stone-300 text-sm">
                  Toutes les photos sont chargées ({allPhotos.length})
                </span>
              )}
            </div>
          </>
        )}
      </main>

      <TicketSidebar photos={allPhotos} onClick={setModalPhotoKey} />

      {modalIndex >= 0 && (
        <PhotoModal
          photos={allPhotos}
          currentIndex={modalIndex}
          onClose={() => setModalPhotoKey(null)}
          onNavigate={(nextIndex) =>
            setModalPhotoKey(allPhotos[nextIndex]?.key ?? null)
          }
        />
      )}
    </div>
  );
}
