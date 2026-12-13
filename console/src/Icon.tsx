/**
 * Jeu d'icônes maison, en SVG inline.
 *
 * La console utilisait des caractères Unicode décoratifs (❖ ◆ ⚿ ◉ ≡). Ils ont deux défauts qu'on
 * ne voit pas sur son propre poste : leur dessin **change d'un système à l'autre** — ce qui est un
 * losange sous Windows devient autre chose sous macOS, et rien du tout là où la police manque —
 * et leurs graisses ne s'accordent pas entre elles, ce qui donne une barre de navigation qui a
 * l'air bricolée. Des tracés SVG rendent exactement pareil partout.
 *
 * Aucune dépendance : une bibliothèque d'icônes pèserait plus lourd que la console entière pour
 * les quinze symboles qu'on utilise réellement.
 *
 * Toutes les icônes partagent la même grille 24×24, la même graisse de trait et `currentColor` —
 * elles héritent donc de la couleur du texte et suivent le thème sans une ligne de plus.
 */

export type IconName =
  | "organizations" | "environments" | "access" | "activity" | "usage"
  | "menu" | "sun" | "moon" | "plus" | "refresh" | "download" | "report"
  | "signOut" | "user" | "check" | "alert" | "lock" | "shield" | "clock";

const PATHS: Record<IconName, JSX.Element> = {
  // Un immeuble : l'organisation cliente, pas un dossier.
  organizations: (
    <>
      <path d="M3 21h18" />
      <path d="M5 21V5a2 2 0 0 1 2-2h6a2 2 0 0 1 2 2v16" />
      <path d="M15 21v-9h2a2 2 0 0 1 2 2v7" />
      <path d="M8.5 7h2M8.5 11h2M8.5 15h2" />
    </>
  ),
  // Un empilement : un environnement est une pile (Dataverse + dépôt + pipeline).
  environments: (
    <>
      <path d="m12 3 9 4.5-9 4.5L3 7.5 12 3Z" />
      <path d="m3 12.5 9 4.5 9-4.5" />
      <path d="m3 16.5 9 4.5 9-4.5" />
    </>
  ),
  access: (
    <>
      <circle cx="8" cy="15" r="4" />
      <path d="m10.9 12.1 8.1-8.1" />
      <path d="m16.5 6.5 2 2" />
      <path d="m14 9 2 2" />
    </>
  ),
  activity: <path d="M3 12h4l3-8 4 16 3-8h4" />,
  usage: (
    <>
      <rect x="4.5" y="11" width="4" height="9" rx="1" />
      <rect x="10" y="6" width="4" height="14" rx="1" />
      <rect x="15.5" y="14" width="4" height="6" rx="1" />
    </>
  ),
  menu: <path d="M4 7h16M4 12h16M4 17h16" />,
  sun: (
    <>
      <circle cx="12" cy="12" r="4" />
      <path d="M12 2v2M12 20v2M2 12h2M20 12h2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M19.1 4.9l-1.4 1.4M6.3 17.7l-1.4 1.4" />
    </>
  ),
  moon: <path d="M21 12.8A9 9 0 1 1 11.2 3a7 7 0 0 0 9.8 9.8Z" />,
  plus: <path d="M12 5v14M5 12h14" />,
  refresh: (
    <>
      <path d="M20 12a8 8 0 1 1-2.3-5.7" />
      <path d="M20 4v4h-4" />
    </>
  ),
  download: (
    <>
      <path d="M12 3v12" />
      <path d="m7 11 5 5 5-5" />
      <path d="M4 20h16" />
    </>
  ),
  report: (
    <>
      <path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8l-5-5Z" />
      <path d="M14 3v5h5" />
      <path d="M9 13h6M9 17h4" />
    </>
  ),
  signOut: (
    <>
      <path d="M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3" />
      <path d="m10 8-4 4 4 4" />
      <path d="M6 12h10" />
    </>
  ),
  user: (
    <>
      <circle cx="12" cy="8" r="4" />
      <path d="M4 21a8 8 0 0 1 16 0" />
    </>
  ),
  check: (
    <>
      <circle cx="12" cy="12" r="9" />
      <path d="m8 12 3 3 5-6" />
    </>
  ),
  alert: (
    <>
      <path d="M12 4 2.5 20h19L12 4Z" />
      <path d="M12 10v4" />
      <path d="M12 17.4v.2" />
    </>
  ),
  lock: (
    <>
      <rect x="4" y="10" width="16" height="10" rx="2" />
      <path d="M8 10V7a4 4 0 0 1 8 0v3" />
    </>
  ),
  shield: (
    <>
      <path d="M12 3 4 6v6c0 4.5 3.4 8.2 8 9 4.6-.8 8-4.5 8-9V6l-8-3Z" />
      <path d="m9 12 2 2 4-4" />
    </>
  ),
  clock: (
    <>
      <circle cx="12" cy="12" r="9" />
      <path d="M12 7v5l3 2" />
    </>
  ),
};

/**
 * `aria-hidden` par défaut : une icône posée à côté de son libellé est **décorative**, et la
 * faire lire par un lecteur d'écran ne ferait que doubler le texte. Passer un `title` la rend au
 * contraire annoncée — à réserver aux icônes seules, sans texte à côté.
 */
export function Icon(props: { name: IconName; size?: number; title?: string; className?: string }) {
  const { name, size = 18, title, className } = props;

  return (
    <svg
      className={className ? `icon ${className}` : "icon"}
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      role={title ? "img" : undefined}
      aria-hidden={title ? undefined : true}
      aria-label={title}
    >
      {title && <title>{title}</title>}
      {PATHS[name]}
    </svg>
  );
}
