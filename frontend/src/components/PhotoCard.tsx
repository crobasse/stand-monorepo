import { memo, useState } from "react";
import { ImageOff } from "lucide-react";
import { type Photo } from "../hooks/usePhotos";
import QuantityButtons from "./QuantityButtons";

interface Props {
  photo: Photo;
  qty: number;
  onClick: () => void;
}

function PhotoCard({ photo, qty, onClick }: Readonly<Props>) {
  const [hasError, setHasError] = useState(false);

  return (
    <div className="relative group aspect-square overflow-hidden rounded-lg bg-stone-800">
      <button
        type="button"
        onClick={onClick}
        aria-label={`Ouvrir l'aperçu de ${photo.key}`}
        className="w-full h-full block focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
      >
        {hasError ? (
          <div className="w-full h-full flex flex-col items-center justify-center gap-1 text-stone-400 text-xs p-2">
            <ImageOff className="size-6" />
            <span>Aperçu indisponible</span>
          </div>
        ) : (
          <img
            src={photo.url}
            alt={photo.key}
            loading="lazy"
            decoding="async"
            onError={() => setHasError(true)}
            className="w-full h-full object-cover transition-transform duration-300 group-hover:scale-105"
          />
        )}
      </button>

      {/* Blue badge */}
      {qty > 0 && (
        <div
          aria-label={`${qty} exemplaire${qty > 1 ? "s" : ""} sélectionné${qty > 1 ? "s" : ""}`}
          className="absolute top-2 right-2 bg-blue-600 text-white text-xs font-bold rounded-full w-6 h-6 flex items-center justify-center shadow-md pointer-events-none"
        >
          {qty}
        </div>
      )}

      <div className="absolute bottom-2 right-2 flex items-center gap-1">
        <QuantityButtons displayQuantity={false} photoKey={photo.key} />
      </div>
    </div>
  );
}

export default memo(PhotoCard);
