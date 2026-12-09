import { Auth0Provider, useAuth0 } from '@auth0/auth0-react';
import { use, useMemo, useState } from 'react';
import App from './App';
import { createLibraryApi } from '../api/api';
import { paths, routeForPath } from './routes';

function SignedInApp() {
  const { isLoading, isAuthenticated, error, user, loginWithRedirect, logout, getAccessTokenSilently } = useAuth0();
  const [actionFailed, setActionFailed] = useState(false);
  const api = useMemo(() => createLibraryApi(async () => {
    const token = await getAccessTokenSilently();
    if (!token) throw new Error('No API access token is available.');
    return token;
  }), [getAccessTokenSilently]);
  if (isLoading) return <p role="status">Checking your session…</p>;

  const signOut = () => {
    setActionFailed(false);
    void logout({ logoutParams: { returnTo: window.location.origin } }).catch(() => setActionFailed(true));
  };

  if (isAuthenticated) return <>
    {actionFailed && <p role="alert">Couldn’t sign out. Try again.</p>}
    <App key={user?.sub} api={api} signOut={signOut} />
  </>;

  return <main className="page">
    <h1>My Little Library</h1>
    {(error || actionFailed) && <p role="alert">Couldn’t sign in. Try again.</p>}
    <button type="button" className="button button-primary" onClick={() => {
      setActionFailed(false);
      const returnTo = window.location.pathname;
      const shelf = returnTo === paths.bookShelf ? new URLSearchParams(window.location.search).get('shelf') : null;
      void loginWithRedirect({ appState: { returnTo, shelf } }).catch(() => setActionFailed(true));
    }}>Sign in</button>
  </main>;
}

type Auth0Config = { domain: string; clientId: string; audience: string };

const configRequest = fetch('/app-config.json')
  .then(response => response.ok ? response.json() as Promise<Auth0Config> : null)
  .catch(() => null);

export default function HostedApp() {
  const config = use(configRequest);
  if (!config) return <p role="alert">Hosted sign-in is not configured.</p>;
  const { domain, clientId, audience } = config;

  return <Auth0Provider domain={domain} clientId={clientId}
    authorizationParams={{ redirect_uri: window.location.origin, audience }}
    onRedirectCallback={(state) => {
      const path = paths[routeForPath(state?.returnTo)];
      const query = path === paths.bookShelf && typeof state?.shelf === 'string' ? `?shelf=${encodeURIComponent(state.shelf)}` : '';
      window.history.replaceState({}, '', path + query);
    }}>
    <SignedInApp />
  </Auth0Provider>;
}