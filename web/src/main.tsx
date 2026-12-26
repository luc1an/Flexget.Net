import React from 'react';
import ReactDOM from 'react-dom/client';
import { createBrowserRouter, RouterProvider } from 'react-router-dom';
import App from './App';
import AuthGate from './AuthGate';
import { AppearanceProvider, useAppearance } from './Appearance';
import { appearanceDefaults, themeNames } from './theme';

function Root() {
  const { value, update } = useAppearance();
  const toggleTheme = () => {
    update(
      appearanceDefaults(themeNames[(themeNames.indexOf(value.theme) + 1) % themeNames.length]),
    );
  };
  return (
    <AuthGate>
      <App mode={value.theme === 'daylight' ? 'light' : 'dark'} onToggleTheme={toggleTheme} />
    </AuthGate>
  );
}

// A data router provides React Router's navigation blocker for unsaved YAML.
// Existing page routes remain in App; no loaders or configuration state are stored here.
const router = createBrowserRouter([{ path: '*', element: <Root /> }]);
ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    <AppearanceProvider>
      <RouterProvider router={router} />
    </AppearanceProvider>
  </React.StrictMode>,
);
