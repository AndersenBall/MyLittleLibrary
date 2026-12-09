export const paths = { library: '/', read: '/read', bookShelf: '/book-shelf', stats: '/stats', statsSlideshow: '/stats/slideshow', add: '/add', importExport: '/import-export' } as const;
export type Route = keyof typeof paths;

export function routeForPath(path: unknown): Route {
  if (path === paths.bookShelf) return 'bookShelf';
  if (path === paths.statsSlideshow) return 'statsSlideshow';
  if (path === paths.importExport) return 'importExport';
  return path === paths.stats ? 'stats' : path === paths.add ? 'add' : path === paths.read ? 'read' : 'library';
}
