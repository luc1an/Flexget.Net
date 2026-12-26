import { afterEach, expect, it, vi } from 'vitest';
import { configurationEditorApi, ConfigurationRequestError } from '../src/configurationEditorApi';
import { configuration, invalid, source, validation } from './configuration-editor-fixtures';
afterEach(() => vi.unstubAllGlobals());
const response = (value: unknown, status = 200) => new Response(JSON.stringify(value), { status });
it('loads exact YAML without caching and strips unrelated fields', async () => {
  const fetch = vi.fn().mockResolvedValue(response({ ...configuration, privatePath: 'PRIVATE' }));
  vi.stubGlobal('fetch', fetch);
  expect(await configurationEditorApi.load()).toEqual(configuration);
  expect(fetch).toHaveBeenCalledWith(
    '/api/management/configuration',
    expect.objectContaining({ cache: 'no-store', credentials: 'same-origin' }),
  );
});
it.each([false, true])('uses header CSRF and original raw UTF-8 text for save=%s', async (save) => {
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(response({ token: 'CSRF_ONLY_HEADER' }))
    .mockResolvedValueOnce(response(save ? { saved: true, taskCount: 1, validation } : validation));
  vi.stubGlobal('fetch', fetch);
  expect(await configurationEditorApi.submit(source, save)).toEqual({ saved: save, validation });
  expect(fetch.mock.calls[1]).toEqual([
    save ? '/api/management/configuration' : '/api/management/configuration/validate',
    expect.objectContaining({
      method: save ? 'PUT' : 'POST',
      body: source,
      credentials: 'same-origin',
      cache: 'no-store',
      headers: {
        Accept: 'application/json',
        'Content-Type': 'text/plain; charset=utf-8',
        'X-CSRF-TOKEN': 'CSRF_ONLY_HEADER',
      },
    }),
  ]);
});
it('decodes a real 422 validation report without echoing arbitrary server messages', async () => {
  vi.stubGlobal(
    'fetch',
    vi
      .fn()
      .mockResolvedValueOnce(response({ token: 'CSRF' }))
      .mockResolvedValueOnce(
        response(
          {
            ...invalid,
            errors: [{ ...invalid.errors[0], message: 'PRIVATE_MARKER', extra: 'PRIVATE' }],
          },
          422,
        ),
      ),
  );
  expect(await configurationEditorApi.submit(source, true)).toEqual({
    saved: false,
    validation: invalid,
  });
});
it.each([400, 401, 403, 409, 413, 415, 422, 500, 503])(
  'provides a safe failure for HTTP %s',
  async (status) => {
    vi.stubGlobal(
      'fetch',
      vi
        .fn()
        .mockResolvedValueOnce(response({ token: 'CSRF' }))
        .mockResolvedValueOnce(response({ error: 'PRIVATE_MARKER' }, status)),
    );
    await expect(configurationEditorApi.submit(source, true)).rejects.toBeInstanceOf(
      ConfigurationRequestError,
    );
    vi.stubGlobal(
      'fetch',
      vi
        .fn()
        .mockResolvedValueOnce(response({ token: 'CSRF' }))
        .mockResolvedValueOnce(response({ error: 'PRIVATE_MARKER' }, status)),
    );
    await expect(configurationEditorApi.submit(source, true)).rejects.not.toThrow('PRIVATE_MARKER');
  },
);
it('recognizes the backend save-unavailable problem detail', async () => {
  vi.stubGlobal(
    'fetch',
    vi
      .fn()
      .mockResolvedValueOnce(response({ token: 'CSRF' }))
      .mockResolvedValueOnce(
        response(
          {
            detail:
              'Private managed source storage is not enabled; mounted configuration is read only.',
          },
          503,
        ),
      ),
  );
  await expect(configurationEditorApi.submit(source, true)).rejects.toMatchObject({
    status: 503,
    saveUnavailable: true,
  });
});
it.each([null, { ...configuration, yaml: null }, { ...configuration, saveEnabled: 'true' }])(
  'rejects malformed load contracts without leaking their values',
  async (value) => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(response(value)));
    await expect(configurationEditorApi.load()).rejects.toBeInstanceOf(ConfigurationRequestError);
  },
);
it.each([
  { saved: false, taskCount: 1, validation },
  { saved: true, taskCount: 2, validation },
  { saved: true, taskCount: 1, validation: invalid },
])('does not confirm activation from an invalid response', async (value) => {
  vi.stubGlobal(
    'fetch',
    vi
      .fn()
      .mockResolvedValueOnce(response({ token: 'CSRF' }))
      .mockResolvedValueOnce(response(value)),
  );
  await expect(configurationEditorApi.submit(source, true)).rejects.toBeInstanceOf(
    ConfigurationRequestError,
  );
});
it('does not submit YAML if CSRF initialization fails', async () => {
  const fetch = vi.fn().mockResolvedValue(response({ token: '' }));
  vi.stubGlobal('fetch', fetch);
  await expect(configurationEditorApi.submit(source, true)).rejects.toMatchObject({ status: 400 });
  expect(fetch).toHaveBeenCalledOnce();
});
