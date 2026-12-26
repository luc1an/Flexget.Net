import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useRef,
  useState,
  type FormEvent,
  type ReactNode,
} from 'react';
import {
  Alert,
  Box,
  Button,
  Card,
  CardContent,
  CircularProgress,
  Stack,
  TextField,
  Typography,
  useTheme,
} from '@mui/material';

import flexgetBrand from './assets/flexget-brand.svg';
import flexgetBrandDark from './assets/flexget-brand-dark.svg';

type User = { username: string };
type SignOutGuard = (proceed: () => void) => boolean;
// A page may defer sign out until its existing discard dialog is confirmed.
// AuthGate stores only the callback, never the page's text or dirty state.
export const SignOutGuardContext = createContext<(guard: SignOutGuard) => () => void>(
  () => () => {},
);
/**
 * The signed-in account and its sign out, for the shell to place (S9.1 Stage 8 final R6). While
 * a shell shows an <c>AccountControl</c>, no floating control is drawn over the page; without
 * one (a page shown on its own), the account stays reachable in a corner.
 */
type Account = {
  username: string;
  busy: boolean;
  error: string | null;
  signOut: () => void;
  place: () => () => void;
};
const AccountContext = createContext<Account | null>(null);

/** The account and its sign out, in the place the shell gives it. */
export function AccountControl({ fallback = false }: { fallback?: boolean }) {
  const account = useContext(AccountContext);
  // The corner fallback never counts as a place, or it would remove itself.
  const place = fallback ? undefined : account?.place;
  useEffect(() => place?.(), [place]);
  if (!account) return null;
  return (
    <Stack spacing={0.5} aria-label="Account" role="group">
      <Stack direction="row" alignItems="center" justifyContent="space-between" spacing={1}>
        <Typography variant="caption" color="text.secondary" sx={{ overflowWrap: 'anywhere' }}>
          Signed in as <Box component="span">{account.username}</Box>
        </Typography>
        <Button size="small" disabled={account.busy} onClick={account.signOut}>
          Sign out
        </Button>
      </Stack>
      {account.error && (
        <Typography variant="caption" color="error" role="alert">
          {account.error}
        </Typography>
      )}
    </Stack>
  );
}

async function getCsrf(): Promise<string> {
  const response = await fetch('/api/auth/csrf', { credentials: 'same-origin' });
  if (!response.ok) throw new Error('Unable to initialize login security.');
  const data = (await response.json()) as { token: string };
  return data.token;
}

export default function AuthGate({ children }: { children: ReactNode }) {
  const theme = useTheme();
  const [user, setUser] = useState<User | null>(null);
  const [checking, setChecking] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const signOutGuard = useRef<SignOutGuard | null>(null);
  // How many shell places show the account; the corner fallback is drawn only without one.
  const [placed, setPlaced] = useState(0);
  const place = useCallback(() => {
    setPlaced((n) => n + 1);
    return () => setPlaced((n) => n - 1);
  }, []);
  const registerSignOutGuard = useCallback((guard: SignOutGuard) => {
    signOutGuard.current = guard;
    return () => {
      if (signOutGuard.current === guard) signOutGuard.current = null;
    };
  }, []);

  const refresh = useCallback(async () => {
    const response = await fetch('/api/auth/me', { credentials: 'same-origin' });
    if (response.status === 401) {
      setUser(null);
      return;
    }
    if (!response.ok) throw new Error('Authentication service unavailable.');
    setUser((await response.json()) as User);
  }, []);

  useEffect(() => {
    refresh()
      .catch((err: unknown) => setError(String(err)))
      .finally(() => setChecking(false));
  }, [refresh]);

  async function login(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const csrf = await getCsrf();
      const response = await fetch('/api/auth/login', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf },
        body: JSON.stringify({ username, password }),
      });
      if (!response.ok)
        throw new Error(
          response.status === 401
            ? 'Invalid credentials or account temporarily locked.'
            : 'Login failed.',
        );
      setPassword('');
      await refresh();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }

  async function logout() {
    setBusy(true);
    setError(null);
    try {
      const csrf = await getCsrf();
      const response = await fetch('/api/auth/logout', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'X-CSRF-TOKEN': csrf },
      });
      if (!response.ok) throw new Error('Logout failed.');
      setUser(null);
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }

  if (checking)
    return (
      <Box sx={{ display: 'grid', placeItems: 'center', minHeight: '100vh' }}>
        <CircularProgress />
      </Box>
    );
  if (!user)
    return (
      <Box sx={{ display: 'grid', placeItems: 'center', minHeight: '100vh', p: 2 }}>
        <Card sx={{ width: '100%', maxWidth: 420 }}>
          <CardContent sx={{ p: 4 }}>
            <Box
              component="img"
              src={theme.palette.mode === 'dark' ? flexgetBrandDark : flexgetBrand}
              alt="FlexGet.NET"
              sx={{
                display: 'block',
                width: '100%',
                maxWidth: 300,
                height: 75,
                objectFit: 'contain',
                objectPosition: 'left center',
                mb: 2,
              }}
            />
            <Typography color="text.secondary" sx={{ mb: 3 }}>
              Sign in to manage your tasks.
            </Typography>
            <Stack component="form" spacing={2} onSubmit={login}>
              {error && <Alert severity="error">{error}</Alert>}
              <TextField
                label="Username"
                autoComplete="username"
                value={username}
                onChange={(e) => setUsername(e.target.value)}
                required
              />
              <TextField
                label="Password"
                type="password"
                autoComplete="current-password"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                required
              />
              <Button type="submit" variant="contained" disabled={busy}>
                {busy ? 'Signing in…' : 'Sign in'}
              </Button>
            </Stack>
          </CardContent>
        </Card>
      </Box>
    );
  return (
    <AccountContext.Provider
      value={{
        username: user.username,
        busy,
        error,
        signOut: () => {
          if (!signOutGuard.current?.(() => void logout())) void logout();
        },
        place,
      }}
    >
      {placed === 0 && (
        <Box
          sx={{
            position: 'fixed',
            right: 16,
            bottom: 16,
            zIndex: 1500,
            bgcolor: 'background.paper',
            p: 1,
            borderRadius: 2,
            boxShadow: 2,
          }}
        >
          <AccountControl fallback />
        </Box>
      )}
      <SignOutGuardContext.Provider value={registerSignOutGuard}>
        {children}
      </SignOutGuardContext.Provider>
    </AccountContext.Provider>
  );
}
