import { NavLink } from "react-router-dom";
import { Download, Settings } from "lucide-react";
import { getPhotosExportUrl } from "../lib/axios";

export default function NavBar() {
  const className = ({ isActive }: { isActive: boolean }) =>
    isActive ? "font-bold" : "opacity-60 hover:opacity-100";

  return (
    <nav className="w-full flex items-center gap-4 px-6 py-3 border-b border-border">
      <NavLink to="/" end className={className}>
        Galerie
      </NavLink>
      <NavLink to="/jobs" className={className}>
        Impressions
      </NavLink>

      <div className="ml-auto flex items-center gap-4">
        <a
          href={getPhotosExportUrl()}
          download
          className="inline-flex items-center gap-1.5 text-sm opacity-75 hover:opacity-100 transition-opacity"
          title="Télécharger toutes les photos haute qualité (full/) en ZIP"
        >
          <Download size={16} />
          <span>Exporter (.zip)</span>
        </a>

        <NavLink
          to="/parameters"
          className={({ isActive }) =>
            `transition-opacity ${className({ isActive })}`
          }
          aria-label="Paramètres"
        >
          <Settings size={18} />
        </NavLink>
      </div>
    </nav>
  );
}
