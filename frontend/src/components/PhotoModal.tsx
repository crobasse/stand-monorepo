import { useEffect, useCallback, useState } from "react";
import { ChevronLeft, ChevronRight, ImageOff, X } from "lucide-react";
import { type Photo } from "../hooks/usePhotos";
import QuantityButtons from "./QuantityButtons";

interface Props {
  photos: (Photo & { copies?: number })[];
  currentIndex: number;
  onClose: () => void;
  onNavigate: (index: number) => void;
}

export default function PhotoModal({
  photos,
  currentIndex,
  onClose,
  onNavigate,
}: Readonly<Props>) {
  const photo = photos[currentIndex];
  const hasPrev = currentIndex > 0;
  const hasNext = currentIndex < photos.length - 1;
  const [failedUrl, setFailedUrl] = useState<string | null>(null);

  const handleKeyDown = useCallback(
    (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
      if (e.key === "ArrowLeft" && hasPrev) onNavigate(currentIndex - 1);
      if (e.key === "ArrowRight" && hasNext) onNavigate(currentIndex + 1);
    },
    [currentIndex, hasPrev, hasNext, onClose, onNavigate],
  );

  useEffect(() => {
    document.addEventListener("keydown", handleKeyDown);
    document.body.style.overflow = "hidden";
    return () => {
      document.removeEventListener("keydown", handleKeyDown);
      document.body.style.overflow = "";
    };
  }, [handleKeyDown]);

  if (!photo) return null;

  const isBroken = failedUrl === photo.url;

  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-label="Aperçu de la photo"
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/80 backdrop-blur-sm"
      onClick={onClose}
    >
      {/* Close button */}
      <button
        type="button"
        onClick={onClose}
        className="absolute top-4 right-4 w-10 h-10 flex items-center justify-center rounded-full bg-white/10 hover:bg-white/20 text-white text-xl transition-colors"
        aria-label="Fermer"
      >
        <X />
      </button>

      {/* Counter */}
      <div className="absolute top-4 left-1/2 -translate-x-1/2 text-white/70 text-sm tabular-nums">
        {currentIndex + 1} / {photos.length}
      </div>

      {/* Prev button */}
      {hasPrev && (
        <button
          type="button"
          onClick={(e) => {
            e.stopPropagation();
            onNavigate(currentIndex - 1);
          }}
          className="absolute left-4 w-12 h-12 flex items-center justify-center rounded-full bg-white/10 hover:bg-white/20 text-white text-2xl transition-colors"
          aria-label="Photo précédente"
        >
          <ChevronLeft />
        </button>
      )}

      {/* Image */}
      {isBroken ? (
        <div
          onClick={(e) => e.stopPropagation()}
          className="flex flex-col items-center justify-center gap-2 rounded-lg bg-stone-900 border border-border px-8 py-12 text-stone-300"
        >
          <ImageOff className="size-8" />
          <p className="text-sm">Impossible d&apos;afficher cette photo.</p>
        </div>
      ) : (
        <img
          src={photo.url}
          alt={photo.key}
          decoding="async"
          onError={() => setFailedUrl(photo.url)}
          onClick={(e) => e.stopPropagation()}
          className="max-h-[90vh] max-w-[90vw] object-contain rounded-lg select-none"
        />
      )}

      {photo.copies !== undefined ? (
        <div className="bg-blue-600 absolute bottom-[6vh] text-white font-bold rounded-full w-7 h-7 flex items-center justify-center shadow pointer-events-none">
          {photo.copies}
        </div>
      ) : (
        <div
          onClick={(e) => e.stopPropagation()}
          className="absolute bottom-[6vh] flex items-center mx-auto"
        >
          <QuantityButtons displayQuantity={true} photoKey={photo.key} />
        </div>
      )}

      {/* Next button */}
      {hasNext && (
        <button
          type="button"
          onClick={(e) => {
            e.stopPropagation();
            onNavigate(currentIndex + 1);
          }}
          className="absolute right-4 w-12 h-12 flex items-center justify-center rounded-full bg-white/10 hover:bg-white/20 text-white text-2xl transition-colors"
          aria-label="Photo suivante"
        >
          <ChevronRight />
        </button>
      )}
    </div>
  );
}
