export const paths = { library: '/', read: '/read', stats: '/stats', statsSlideshow: '/stats/slideshow', add: '/add' } as const;
export type Route = keyof typeof paths;

export function routeForPath(path: unknown): Route {
  if (path === paths.statsSlideshow) return 'statsSlideshow';
  return path === paths.stats ? 'stats' : path === paths.add ? 'add' : path === paths.read ? 'read' : 'library';
}
