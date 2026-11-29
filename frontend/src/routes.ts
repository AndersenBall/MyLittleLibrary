export const paths = { library: '/', read: '/read', stats: '/stats', add: '/add' } as const;
export type Route = keyof typeof paths;

export function routeForPath(path: unknown): Route {
  return path === paths.stats ? 'stats' : path === paths.add ? 'add' : path === paths.read ? 'read' : 'library';
}
