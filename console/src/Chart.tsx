/**
 * Deux graphiques, en SVG écrit à la main.
 *
 * Pas de bibliothèque : les deux formes dont la console a besoin tiennent en une centaine de
 * lignes, alors que le moindre paquet de graphiques pèse plusieurs fois le poids de l'application
 * entière et impose son propre modèle de thème — qu'il faudrait ensuite réaccorder au nôtre en
 * clair ET en sombre.
 *
 * **Le texte n'est jamais dans le SVG.** Un `<text>` à l'intérieur d'un viewBox mis à l'échelle
 * grandit avec le dessin : lisible sur téléphone, énorme sur un panneau large. Les libellés sont
 * donc du HTML posé autour du tracé, à une taille qui ne dépend pas de la largeur.
 *
 * Un graphique ne remplace pas le tableau qui l'accompagne : il en donne la forme d'un coup d'œil,
 * le tableau reste la source exacte et lisible par un lecteur d'écran.
 */

export interface Point {
  label: string;
  value: number;
}

const niceMax = (max: number): number => {
  if (max <= 0) {
    return 1;
  }

  // Un plafond « rond » (10, 25, 50, 100…) plutôt que la valeur brute : l'échelle reste stable
  // quand une donnée bouge un peu, donc deux consultations successives se comparent à l'œil.
  const magnitude = 10 ** Math.floor(Math.log10(max));
  const steps = [1, 1.25, 1.5, 2, 2.5, 3, 4, 5, 7.5, 10];
  return magnitude * (steps.find((s) => max <= magnitude * s) ?? 10);
};

/**
 * Évolution mensuelle : aire + ligne. Un seul mois ne fait pas une tendance — on affiche alors un
 * point isolé plutôt qu'une droite qui suggérerait une progression inexistante.
 */
export function TrendChart(props: { points: Point[]; ariaLabel: string; unit?: string }) {
  const { points, ariaLabel, unit } = props;

  if (points.length === 0) {
    return null;
  }

  const W = 600;
  const H = 150;
  const padY = 12;
  const max = niceMax(Math.max(...points.map((p) => p.value)));
  const x = (i: number) => (points.length === 1 ? W / 2 : (i * W) / (points.length - 1));
  const y = (v: number) => padY + (1 - v / max) * (H - padY * 2);

  const line = points.map((p, i) => `${i === 0 ? "M" : "L"}${x(i).toFixed(1)} ${y(p.value).toFixed(1)}`).join(" ");
  const area = `${line} L${x(points.length - 1).toFixed(1)} ${H} L${x(0).toFixed(1)} ${H} Z`;

  return (
    <figure className="chart">
      <figcaption className="chart-head">
        <span className="eyebrow">{ariaLabel}</span>
        <span className="chart-scale">
          {max.toLocaleString()} {unit}
        </span>
      </figcaption>

      <svg className="chart-plot" viewBox={`0 0 ${W} ${H}`} role="img" aria-label={ariaLabel} preserveAspectRatio="none">
        {[0.25, 0.5, 0.75].map((r) => (
          <line key={r} className="chart-grid" x1={0} x2={W} y1={padY + r * (H - padY * 2)} y2={padY + r * (H - padY * 2)} />
        ))}
        {points.length > 1 && <path className="chart-area" d={area} />}
        {points.length > 1 && <path className="chart-line" d={line} />}
        {/* Un `<circle>` deviendrait une ellipse : le viewBox est étiré horizontalement. Un tracé
            de longueur nulle à bout rond se dessine, lui, comme un disque en unités d'écran — son
            diamètre vient de l'épaisseur du trait, que `non-scaling-stroke` fige. */}
        {points.map((p, i) => (
          <path key={p.label} className="chart-dot" d={`M${x(i).toFixed(1)} ${y(p.value).toFixed(1)} l0 0`} />
        ))}
      </svg>

      <div className="chart-x">
        {points.map((p) => (
          <span key={p.label}>{p.label}</span>
        ))}
      </div>
    </figure>
  );
}

/**
 * Répartition : une barre par ligne, libellé et valeur en HTML de part et d'autre. Les barres se
 * lisent en proportion de la plus grande — c'est la comparaison qui intéresse, pas la valeur
 * absolue, que la colonne de droite donne déjà.
 */
export function BarRows(props: { points: Point[]; total?: number }) {
  const { points, total } = props;

  if (points.length === 0) {
    return null;
  }

  const max = Math.max(...points.map((p) => p.value), 1);

  return (
    <div className="bars">
      {points.map((p) => (
        <div className="bar-row" key={p.label}>
          <span className="bar-label" title={p.label}>{p.label}</span>
          {/* `preserveAspectRatio="none"` : la barre est un rectangle, l'étirer horizontalement ne
              la déforme pas — et ça évite de recalculer une largeur en pixels au redimensionnement. */}
          <svg className="bar-track" viewBox="0 0 100 10" preserveAspectRatio="none" aria-hidden="true">
            <rect className="bar-fill" x="0" y="0" height="10" width={Math.max((p.value / max) * 100, 0.6)} />
          </svg>
          <span className="bar-value">
            {p.value.toLocaleString()}
            {total ? <small>{Math.round((p.value / total) * 100)} %</small> : null}
          </span>
        </div>
      ))}
    </div>
  );
}
