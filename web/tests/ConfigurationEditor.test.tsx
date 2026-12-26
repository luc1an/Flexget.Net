import { StrictMode, useImperativeHandle, type Ref } from 'react';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, Link, RouterProvider } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import ConfigurationEditor from '../src/ConfigurationEditor';
import { configurationEditorApi, ConfigurationRequestError } from '../src/configurationEditorApi';
import type { YamlEditorHandle } from '../src/YamlEditor';
import { configuration, source, validation, invalid } from './configuration-editor-fixtures';

const { locate, find } = vi.hoisted(() => ({ locate: vi.fn(), find: vi.fn() }));
vi.mock('../src/configurationEditorApi', async (original) => ({
  ...(await original<typeof import('../src/configurationEditorApi')>()),
  configurationEditorApi: { load: vi.fn(), submit: vi.fn() },
}));
// Page behavior is independent of editor DOM measurement. The real CodeMirror
// integration, diagnostics, line endings and keyboard history have separate tests.
vi.mock('../src/YamlEditor', () => ({
  default: ({
    value,
    onChange,
    disabled,
    ref,
  }: {
    value: string;
    onChange: (value: string) => void;
    disabled: boolean;
    ref: Ref<YamlEditorHandle>;
  }) => {
    useImperativeHandle(ref, () => ({ locate, find }));
    return (
      <textarea
        aria-label="YAML configuration"
        value={value}
        disabled={disabled}
        onChange={(e) => onChange(e.target.value)}
      />
    );
  },
}));
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(configurationEditorApi.load).mockResolvedValue(configuration);
  vi.mocked(configurationEditorApi.submit).mockResolvedValue({ saved: false, validation });
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});
function show(strict = false) {
  const router = createMemoryRouter(
    [
      {
        path: '/configuration',
        element: (
          <>
            <Link to="/settings">Settings</Link>
            <ConfigurationEditor />
          </>
        ),
      },
      { path: '/settings', element: <p>Settings destination</p> },
    ],
    { initialEntries: ['/settings', '/configuration'], initialIndex: 1 },
  );
  const element = <RouterProvider router={router} />;
  render(strict ? <StrictMode>{element}</StrictMode> : element);
  return router;
}
async function edit() {
  const input = await screen.findByRole('textbox', { name: 'YAML configuration' });
  fireEvent.change(input, { target: { value: 'tasks:\n  edited: {seen: false}\n' } });
  return input as HTMLTextAreaElement;
}
const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
it('loads active YAML and begins clean with all editor actions available', async () => {
  show();
  const input = (await screen.findByRole('textbox')) as HTMLTextAreaElement;
  // A textarea mock normalizes CRLF; exact submission is asserted in API tests.
  expect(input.value).toBe(source.replace(/\r\n/g, '\n'));
  expect(screen.queryByText('Unsaved changes')).toBeNull();
  expect(button('Save Configuration').disabled).toBe(false);
  await userEvent.click(button('Find / replace'));
  expect(find).toHaveBeenCalledOnce();
  expect(screen.queryByRole('button', { name: 'Load Variables' })).toBeNull();
});
it('keeps loading explicit and does not invent an empty document after load failure', async () => {
  vi.mocked(configurationEditorApi.load).mockRejectedValue(new Error('PRIVATE_MARKER'));
  show();
  expect(screen.getByLabelText('Loading configuration')).toBeTruthy();
  expect(await screen.findByText(/Request failed. Check your connection/)).toBeTruthy();
  expect(screen.queryByRole('textbox')).toBeNull();
  expect(screen.queryByText('PRIVATE_MARKER')).toBeNull();
  vi.mocked(configurationEditorApi.load).mockResolvedValue(configuration);
  await userEvent.click(button('Reload'));
  expect(await screen.findByRole('textbox')).toBeTruthy();
});
it('submits current text for validation and distinguishes success from compatibility warnings', async () => {
  show();
  const input = await edit();
  await userEvent.click(button('Validate'));
  expect(await screen.findByText(/Structural validation passed/)).toBeTruthy();
  expect(screen.getByText(/Plugin schemas and full upstream/)).toBeTruthy();
  expect(configurationEditorApi.submit).toHaveBeenCalledWith(
    input.value,
    false,
    expect.any(AbortSignal),
  );
  expect(screen.getByText('Unsaved changes')).toBeTruthy();
});
it('shows syntax locations and navigates to the offending line', async () => {
  vi.mocked(configurationEditorApi.submit).mockResolvedValue({ saved: false, validation: invalid });
  show();
  await edit();
  await userEvent.click(button('Validate'));
  expect(await screen.findByText('YAML syntax is invalid.')).toBeTruthy();
  expect(screen.getByText(/Line 3, column 4/)).toBeTruthy();
  await userEvent.click(button('Go to line 3'));
  expect(locate).toHaveBeenCalledWith(invalid.errors[0]);
  expect(screen.queryByText(/Configuration saved and activated/)).toBeNull();
});
it('distinguishes structural rejection from malformed YAML', async () => {
  vi.mocked(configurationEditorApi.submit).mockResolvedValue({
    saved: false,
    validation: { ...invalid, yamlValid: true },
  });
  show();
  await edit();
  await userEvent.click(button('Validate'));
  expect(
    await screen.findByText(/YAML syntax passed, but task\/template structure was rejected/),
  ).toBeTruthy();
});
it('confirms activation before clearing dirty state and saves the exact initially loaded text', async () => {
  vi.mocked(configurationEditorApi.submit).mockResolvedValue({ saved: true, validation });
  show();
  await screen.findByRole('textbox');
  await userEvent.click(button('Save Configuration'));
  expect(configurationEditorApi.submit).toHaveBeenCalledWith(source, true, expect.any(AbortSignal));
  expect(await screen.findByText(/Configuration saved and activated/)).toBeTruthy();
  await edit();
  await userEvent.click(button('Save Configuration'));
  await screen.findByText(/Configuration saved and activated/);
  expect(screen.queryByText('Unsaved changes')).toBeNull();
  expect(screen.getByText(/Saving does not authorize execution/)).toBeTruthy();
});
it.each([
  new ConfigurationRequestError(409),
  new ConfigurationRequestError(422),
  new Error('PRIVATE_MARKER'),
])('keeps edits and dirty state after save failure %s', async (error) => {
  vi.mocked(configurationEditorApi.submit).mockRejectedValue(error);
  show();
  const input = await edit();
  const before = input.value;
  await userEvent.click(button('Save Configuration'));
  await waitFor(() => expect(button('Save Configuration').disabled).toBe(false));
  expect(input.value).toBe(before);
  expect(screen.getByText('Unsaved changes')).toBeTruthy();
  expect(screen.queryByText(/Configuration saved and activated/)).toBeNull();
  expect(screen.queryByText('PRIVATE_MARKER')).toBeNull();
});
it('retains the YAML and validation errors when save is rejected', async () => {
  vi.mocked(configurationEditorApi.submit).mockResolvedValue({ saved: false, validation: invalid });
  show();
  const input = await edit();
  await userEvent.click(button('Save Configuration'));
  await screen.findByText('YAML syntax is invalid.');
  expect(input.value).toContain('edited:');
  expect(screen.getByText('Unsaved changes')).toBeTruthy();
});
it('allows editing and validation when saving is unavailable', async () => {
  vi.mocked(configurationEditorApi.load).mockResolvedValue({
    ...configuration,
    saveEnabled: false,
  });
  show();
  await edit();
  expect(button('Save Configuration').disabled).toBe(true);
  expect(screen.getByText(/Saving is unavailable because/)).toBeTruthy();
  await userEvent.click(button('Validate'));
  await screen.findByText(/Structural validation passed/);
});
it('disables saving if the server reports that managed storage is no longer enabled', async () => {
  vi.mocked(configurationEditorApi.submit).mockRejectedValue(
    new ConfigurationRequestError(503, true),
  );
  show();
  await edit();
  await userEvent.click(button('Save Configuration'));
  expect(await screen.findByText(/Saving is unavailable because/)).toBeTruthy();
  expect(button('Save Configuration').disabled).toBe(true);
});
it('prevents duplicate submissions and editing during a pending save', async () => {
  let resolve!: (value: { saved: boolean; validation: typeof validation }) => void;
  vi.mocked(configurationEditorApi.submit).mockImplementation(
    () =>
      new Promise((done) => {
        resolve = done;
      }),
  );
  show();
  const input = await edit();
  const save = button('Save Configuration');
  fireEvent.click(save);
  fireEvent.click(save);
  expect(configurationEditorApi.submit).toHaveBeenCalledOnce();
  expect(input.disabled).toBe(true);
  expect(button('Reload').disabled).toBe(true);
  expect(button('Validate').disabled).toBe(true);
  expect(screen.queryByText(/Configuration saved and activated/)).toBeNull();
  await act(async () => resolve({ saved: true, validation }));
  expect(await screen.findByText(/Configuration saved and activated/)).toBeTruthy();
});
it('prompts on reload, keeps edits on cancellation/failure, then replaces only after success', async () => {
  show();
  const input = await edit();
  const before = input.value;
  await userEvent.click(button('Reload'));
  await userEvent.click(button('Keep editing'));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(configurationEditorApi.load).toHaveBeenCalledOnce();
  expect(input.value).toBe(before);
  vi.mocked(configurationEditorApi.load).mockRejectedValueOnce(new Error('PRIVATE_MARKER'));
  await userEvent.click(button('Reload'));
  await userEvent.click(button('Discard and reload'));
  await screen.findByText(/Request failed/);
  expect(input.value).toBe(before);
  expect(screen.getByText('Unsaved changes')).toBeTruthy();
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  await userEvent.click(button('Reload'));
  await userEvent.click(button('Discard and reload'));
  await waitFor(() => expect(screen.queryByText('Unsaved changes')).toBeNull());
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect((screen.getByRole('textbox') as HTMLTextAreaElement).value).toBe(
    source.replace(/\r\n/g, '\n'),
  );
});
it('protects in-app links and browser history navigation', async () => {
  const router = show();
  await edit();
  await userEvent.click(screen.getByRole('link', { name: 'Settings' }));
  expect(await screen.findByRole('dialog', { name: 'Leave Configuration Editor?' })).toBeTruthy();
  await userEvent.click(button('Keep editing'));
  expect(router.state.location.pathname).toBe('/configuration');
  await act(async () => {
    await router.navigate(-1);
  });
  expect(await screen.findByRole('dialog', { name: 'Leave Configuration Editor?' })).toBeTruthy();
  await userEvent.click(button('Leave editor'));
  expect(await screen.findByText('Settings destination')).toBeTruthy();
});
it('registers beforeunload only while there are unsaved changes', async () => {
  show();
  await screen.findByRole('textbox');
  expect(window.dispatchEvent(new Event('beforeunload', { cancelable: true }))).toBe(true);
  await edit();
  expect(window.dispatchEvent(new Event('beforeunload', { cancelable: true }))).toBe(false);
  vi.mocked(configurationEditorApi.submit).mockResolvedValue({ saved: true, validation });
  await userEvent.click(button('Save Configuration'));
  await screen.findByText(/Configuration saved and activated/);
  expect(window.dispatchEvent(new Event('beforeunload', { cancelable: true }))).toBe(true);
});
it.each([401, 403])(
  'respects authorization failure %s without losing local edits',
  async (status) => {
    vi.mocked(configurationEditorApi.submit).mockRejectedValue(
      new ConfigurationRequestError(status),
    );
    show();
    const input = await edit();
    await userEvent.click(button('Save Configuration'));
    await screen.findByText(/Your session has expired or access was denied/);
    expect(input.value).toContain('edited:');
    expect(input.disabled).toBe(true);
    expect(button('Save Configuration').disabled).toBe(true);
  },
);
it('does not render configuration on an unauthorized initial load', async () => {
  vi.mocked(configurationEditorApi.load).mockRejectedValue(new ConfigurationRequestError(401));
  show();
  await screen.findByText(/Your session has expired/);
  expect(screen.queryByRole('textbox')).toBeNull();
});
it('survives StrictMode aborted initial requests without keeping actions locked', async () => {
  show(true);
  await screen.findByRole('textbox');
  await waitFor(() => expect(button('Validate').disabled).toBe(false));
  await userEvent.click(button('Validate'));
  expect(await screen.findByText(/Structural validation passed/)).toBeTruthy();
});
