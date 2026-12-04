import { useState } from 'react';

export function Cover({ src, title, authors, className = '', lazy = false }: {
  src?: string | null; title: string; authors: string[]; className?: string; lazy?: boolean;
}) {
  const [brokenSrc, setBrokenSrc] = useState<string>();
  return <div className={`cover ${className}`}>
    {src && src !== brokenSrc ? <img src={src} loading={lazy ? 'lazy' : undefined} referrerPolicy="no-referrer"
      alt={`Cover of ${title}`} onError={() => setBrokenSrc(src)} />
      : <div className="cover-fallback" aria-label={`No cover available for ${title}`}><span className="fallback-mark">ML</span><strong>{title}</strong><small>{authors.join(', ') || 'Unknown author'}</small></div>}
  </div>;
}
