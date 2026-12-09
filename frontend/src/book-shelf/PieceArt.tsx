const books = {
  fern: { title: 'Fern Atlas', color: '#426d56', top: 8, mark: '❧' },
  moon: { title: 'Moon Tales', color: '#555575', top: 16, mark: '☾' },
  honey: { title: 'Honey Days', color: '#a95237', top: 23, mark: '✳' },
};
export const pieces = {
  fern: books.fern.title, moon: books.moon.title, honey: books.honey.title,
  plant: 'Potted fern', candle: 'Amber candle', dawn: 'Sunrise bookend', dusk: 'Dusk bookend',
};
export type Piece = keyof typeof pieces;

// A shared baseline keeps the miniatures resting on the wood in every spot.
export default function PieceArt({ piece }: { piece: Piece }) {
  let art;
  if (piece === 'fern' || piece === 'moon' || piece === 'honey') {
    const { color, title, top, mark } = books[piece];
    art = <g transform={`translate(0 ${top})`}>
      <rect x="12" width="40" height={88 - top} rx="3" fill={color} />
      <path d={`M17 1v${86 - top}`} stroke="#000" opacity=".24" strokeWidth="3" />
      <g fill="#fbe3ab" textAnchor="middle" fontFamily="Georgia, serif"><text x="34" y="23" fontSize="16">{mark}</text><text x="34" y="39" fontSize="8">{title.split(' ')[0]}</text><text x="34" y="49" fontSize="8">{title.split(' ')[1]}</text></g>
      <path d={`M22 5h25 M22 ${82 - top}h25`} stroke="#e1bd7b" />
    </g>;
  } else if (piece === 'plant') {
    art = <><path d="M32 64Q34 42 21 24m11 37q2-21 12-29" fill="none" stroke="#506743" strokeWidth="2.5" />
      <path d="M27 39Q8 38 10 20q17 3 17 19m6 11Q16 52 13 40q12-3 20 10m2-12q-9-13 0-23 8 11 0 23" fill="#638661" /><path d="M37 46q1-22 16-23 0 16-16 23m-4 9q6-15 20-12-5 12-20 12" fill="#345e49" />
      <path d="M17 61h30l-5 26H22z" fill="#b4684e" /><rect x="15" y="58" width="34" height="7" rx="2" fill="#ce8765" /><path d="M23 70h18" stroke="#efc297" strokeDasharray="2 3" /></>;
  } else if (piece === 'candle') {
    art = <><circle cx="32" cy="42" r="23" fill="#ffe3a2" opacity=".32" /><path d="M32 51q-10-4 0-19 9 14 0 19" fill="#e9a23c" /><path d="M32 54v-7" stroke="#67412e" strokeWidth="2" /><rect x="16" y="53" width="32" height="35" rx="5" fill="#ac653c" /><ellipse cx="32" cy="54" rx="16" ry="3" fill="#f2d9a7" /><rect x="20" y="62" width="24" height="16" rx="2" fill="#f1deba" /><path d="m32 65 3 5-3 5-3-5z" fill="#a16a38" /></>;
  } else {
    const sunrise = piece === 'dawn';
    art = <g transform={sunrise ? undefined : 'translate(64 0) scale(-1 1)'}>
      <path d="M8 80a42 42 0 0 1 42-42v42z" fill={sunrise ? '#bd7957' : '#687283'} />
      <path d="M16 79a34 34 0 0 1 33-33m-25 33a26 26 0 0 1 25-25m-17 25a18 18 0 0 1 17-17" stroke={sunrise ? '#f5cb91' : '#cdd5cf'} strokeWidth="3" fill="none" /><rect x="5" y="80" width="49" height="8" rx="2" fill={sunrise ? '#89573f' : '#475463'} />
    </g>;
  }
  return <svg className="shelf-art" aria-hidden="true" viewBox="0 0 64 88">{art}</svg>;
}
