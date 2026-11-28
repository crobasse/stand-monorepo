import { useState } from "react";
import { ImageOff } from "lucide-react";
import { useJob } from "@/hooks/useJob";
import type { JobPhoto } from "@/types/job";
import PhotoModal from "./PhotoModal";

function JobPhotoThumbnail({
  photo,
  index,
  onSelect,
}: Readonly<{
  photo: JobPhoto;
  index: number;
  onSelect: () => void;
}>) {
  const initialSrc = photo.thumbnailUrl ?? photo.url;
  const [src, setSrc] = useState(initialSrc);
  const [broken, setBroken] = useState(false);

  const handleError = () => {
    // If thumbnailUrl failed (e.g. legacy object without low/), fall back to full url once
    if (src !== photo.url && photo.url) {
      setSrc(photo.url);
    } else {
      setBroken(true);
    }
  };

  return (
    <button
      type="button"
      onClick={onSelect}
      aria-label={`Ouvrir la photo ${index + 1} (${photo.copies} tirage${photo.copies > 1 ? "s" : ""})`}
      className="relative cursor-pointer rounded overflow-hidden focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
    >
      {broken ? (
        <div className="w-28 h-40 rounded bg-stone-800 border border-border flex flex-col items-center justify-center gap-1 text-stone-400 text-[11px] px-2">
          <ImageOff className="size-5" />
          <span>Indisponible</span>
        </div>
      ) : (
        <img
          src={src}
          alt={photo.photoStorageKey}
          loading="lazy"
          decoding="async"
          onError={handleError}
          className="max-w-60 h-40 rounded object-contain bg-stone-800"
        />
      )}
      <div className="absolute top-2 right-2 bg-blue-600 text-white text-xs font-bold rounded-full w-6 h-6 flex items-center justify-center shadow-md pointer-events-none tabular-nums">
        {photo.copies}
      </div>
    </button>
  );
}

export default function JobPhotoPreview({
  jobId,
}: Readonly<{ jobId: string }>) {
  const { data, isPending, isError } = useJob(jobId);
  const [modalIndex, setModalIndex] = useState<number | null>(null);

  if (isPending) {
    return (
      <div className="flex gap-2 p-3">
        {Array.from({ length: 3 }).map((_, i) => (
          <div
            key={i}
            className="w-28 h-40 rounded bg-stone-800 animate-pulse"
          />
        ))}
      </div>
    );
  }

  if (isError || !data?.photos || data.photos.length === 0) {
    return (
      <p className="px-3 py-2 text-xs text-red-400 text-left">
        Impossible de charger les photos (job introuvable ou erreur serveur).
      </p>
    );
  }

  const totalCopies = data.photos.reduce((sum, p) => sum + p.copies, 0);

  return (
    <div className="flex flex-wrap items-end gap-2 p-3">
      {data.photos.map((p, i) => (
        <JobPhotoThumbnail
          key={`${p.photoStorageKey}-${i}`}
          photo={p}
          index={i}
          onSelect={() => setModalIndex(i)}
        />
      ))}
      <p className="text-xs text-stone-400 ml-1 self-end pb-1">
        {data.photos.length} photo{data.photos.length > 1 ? "s" : ""} ·{" "}
        {totalCopies} tirage{totalCopies > 1 ? "s" : ""}
      </p>
      {modalIndex !== null && (
        <PhotoModal
          photos={data.photos.map((p) => ({
            url: p.url,
            key: p.photoStorageKey,
            copies: p.copies,
          }))}
          currentIndex={modalIndex}
          onClose={() => setModalIndex(null)}
          onNavigate={setModalIndex}
        />
      )}
    </div>
  );
}
