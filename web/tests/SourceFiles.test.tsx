import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, expect, it, vi } from 'vitest';
import SourceFiles from '../src/SourceFiles';
import { sourceApi } from '../src/SourceFiles';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
const info = { uploadEnabled: true, activeSource: 'mounted', maxConfigurationBytes: 1048576, maxDatabaseBytes: 134217728 };
it('host mode shows availability without upload controls', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify({ ...info, uploadEnabled: false }))));
  render(<SourceFiles onActivated={() => {}} />);
  expect(await screen.findByText(/Uploads are available only in container deployments/)).toBeTruthy();
  expect(screen.queryByLabelText(/Sanitized configuration/)).toBeNull();
});
it('uploads both files with header CSRF, requires confirmation and refreshes discovery', async () => {
  const fetch = vi.fn().mockResolvedValueOnce(new Response(JSON.stringify(info)))
    .mockResolvedValueOnce(new Response(JSON.stringify({ token: 'SYNTHETIC_CSRF' })))
    .mockResolvedValueOnce(new Response(JSON.stringify({ activeSource: 'uploaded', taskCount: 2 })));
  vi.stubGlobal('fetch', fetch); const activated = vi.fn(); render(<SourceFiles onActivated={activated} />);
  const yaml = new File(['tasks: {}'], 'config.yml'), db = new File([new Uint8Array(100)], 'db-config.sqlite');
  fireEvent.change(await screen.findByLabelText('Sanitized configuration (config.yml)'), { target: { files: [yaml] } });
  fireEvent.change(screen.getByLabelText('Copied database (db-config.sqlite)'), { target: { files: [db] } });
  const button = screen.getByRole('button', { name: 'Validate and reload copies' }) as HTMLButtonElement;
  expect(button.disabled).toBe(true);
  await userEvent.click(screen.getByRole('checkbox')); await userEvent.click(button);
  expect(await screen.findByText(/Copies validated and activated. 2 configured tasks/)).toBeTruthy(); expect(activated).toHaveBeenCalledOnce();
  const [path, options] = fetch.mock.calls[2]; expect(path).toBe('/api/management/sources');
  expect(options.headers).toEqual({ 'X-CSRF-TOKEN': 'SYNTHETIC_CSRF' }); expect(options.body.get('configuration')).toBe(yaml);
  expect(options.body.get('database')).toBe(db); expect(options.body.get('sanitized')).toBe('true');
  expect(String(path)).not.toContain('SYNTHETIC_CSRF');
});
it('does not display server error bodies and keeps discovery unchanged after rejection', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify(info)))
    .mockResolvedValueOnce(new Response(JSON.stringify({ token: 'SYNTHETIC_CSRF' })))
    .mockResolvedValueOnce(new Response('PRIVATE_ERROR_TOKEN', { status: 422 })));
  const activated = vi.fn(); render(<SourceFiles onActivated={activated} />);
  fireEvent.change(await screen.findByLabelText('Sanitized configuration (config.yml)'), { target: { files: [new File(['tasks: {}'], 'config.yml')] } });
  fireEvent.change(screen.getByLabelText('Copied database (db-config.sqlite)'), { target: { files: [new File([new Uint8Array(100)], 'db-config.sqlite')] } });
  await userEvent.click(screen.getByRole('checkbox')); await userEvent.click(screen.getByRole('button', { name: 'Validate and reload copies' }));
  expect(await screen.findByText(/Validation failed/)).toBeTruthy(); expect(screen.queryByText('PRIVATE_ERROR_TOKEN')).toBeNull(); expect(activated).not.toHaveBeenCalled();
});
it('rejects unsafe source metadata and strips extra properties', async () => {
  vi.stubGlobal('fetch', vi.fn().mockResolvedValueOnce(new Response(JSON.stringify({ ...info, privatePath: 'PRIVATE' })))
    .mockResolvedValueOnce(new Response(JSON.stringify({ ...info, activeSource: '../../private' }))));
  expect(await sourceApi.info()).toEqual(info); await expect(sourceApi.info()).rejects.toThrow('Invalid source metadata');
});
