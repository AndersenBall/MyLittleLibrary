import { isBook, type Piece } from './shelf';

// A shared baseline keeps the miniatures resting on the wood in every spot.
export default function PieceArt({ piece }: { piece: Piece }) {
  let art;
  if (isBook(piece)) {
    return <span aria-hidden="true" className={`shelf-spine spine-${piece.color}`}><span>{piece.title}</span></span>;
  }
  if (piece === 'plant') {
    art = <><path d="M32 64Q34 42 21 24m11 37q2-21 12-29" fill="none" stroke="#506743" strokeWidth="2.5" />
      <path d="M27 39Q8 38 10 20q17 3 17 19m6 11Q16 52 13 40q12-3 20 10m2-12q-9-13 0-23 8 11 0 23" fill="#638661" /><path d="M37 46q1-22 16-23 0 16-16 23m-4 9q6-15 20-12-5 12-20 12" fill="#345e49" />
      <path d="M17 61h30l-5 26H22z" fill="#b4684e" /><rect x="15" y="58" width="34" height="7" rx="2" fill="#ce8765" /><path d="M23 70h18" stroke="#efc297" strokeDasharray="2 3" /></>;
  } else if (piece === 'candle') {
    art = <><circle cx="32" cy="42" r="23" fill="#ffe3a2" opacity=".32" /><path d="M32 51q-10-4 0-19 9 14 0 19" fill="#e9a23c" /><path d="M32 54v-7" stroke="#67412e" strokeWidth="2" /><rect x="16" y="53" width="32" height="35" rx="5" fill="#ac653c" /><ellipse cx="32" cy="54" rx="16" ry="3" fill="#f2d9a7" /><rect x="20" y="62" width="24" height="16" rx="2" fill="#f1deba" /><path d="m32 65 3 5-3 5-3-5z" fill="#a16a38" /></>;
  } else if (piece === 'cat') {
    art = <>
      <path d="M43 81q16 4 14-13-1-6-5-7" fill="none" stroke="#b87957" strokeWidth="6" strokeLinecap="round" />
      <path d="M15 87q-3-18 10-28h14q12 11 8 28z" fill="#d5a281" />
      <path d="M16 49l2-16 10 8h7l10-8 2 17c0 11-7 17-16 17s-16-6-15-18z" fill="#efd0a7" />
      <path d="m20 39-1 8 7-4m17-4 1 8-7-4" fill="#bd7f72" />
      <path d="M22 53q3 3 6 0m7 0q3 3 6 0m-11 5h3m-9 24v4m13-4v4" fill="none" stroke="#57443b" strokeWidth="1.7" strokeLinecap="round" />
      <path d="M23 66q8 5 17 0" fill="none" stroke="#55786c" strokeWidth="3" /><circle cx="32" cy="70" r="3" fill="#e9b957" />
    </>;
  } else if (piece === 'mushroom') {
    art = <>
      <path d="M26 61h12q-2 14 4 23-8 8-20 1 6-10 4-24z" fill="#ebd4ad" />
      <ellipse cx="32" cy="63" rx="25" ry="6" fill="#8f4e3e" />
      <path d="M7 62c2-13 12-29 25-29s23 16 25 29c-14 3-37 3-50 0z" fill="#b95d48" />
      <g fill="#f9e3b5"><ellipse cx="23" cy="48" rx="4" ry="3" /><ellipse cx="35" cy="41" rx="3" ry="2" /><ellipse cx="44" cy="55" rx="5" ry="3" /><circle cx="16" cy="57" r="2" /><circle cx="32" cy="55" r="2.5" /></g>
    </>;
  } else {
    const sunrise = piece.kind === 'dawn';
    return <svg className="shelf-art shelf-bookend" aria-hidden="true" viewBox="0 0 64 64">
      <g transform={piece.side === 'left' ? 'translate(64 0) scale(-1 1)' : undefined}>
        <path className="shelf-bookend-face" d="M3 56Q9 18 64 6v50Z" fill={sunrise ? '#bd7957' : '#687283'} />
        <path d="M14 54Q26 26 60 17M26 54Q38 36 60 29" stroke={sunrise ? '#f5cb91' : '#cdd5cf'} strokeWidth="3" fill="none" />
        <path d="M0 56h64v8H0z" fill={sunrise ? '#89573f' : '#475463'} />
      </g>
    </svg>;
  }
  return <svg className="shelf-art" aria-hidden="true" viewBox="0 0 64 88">{art}</svg>;
}
