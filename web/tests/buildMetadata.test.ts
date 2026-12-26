// @vitest-environment node
import { execFileSync } from 'node:child_process';
import { beforeEach, expect, it, vi } from 'vitest';
import { getBuildMetadata } from '../buildMetadata';

vi.mock('node:child_process', () => {
  const execFileSync = vi.fn();
  return { default: { execFileSync }, execFileSync };
});
beforeEach(() => vi.resetAllMocks());
it('derives a version tag and Git identity when available', () => {
  vi.mocked(execFileSync).mockImplementation((_file, args) => {
    const command = (args as string[]).join(' ');
    return command.startsWith('describe')
      ? 'v1.2.3-preview'
      : command.includes('--abbrev-ref')
        ? 'main'
        : 'a'.repeat(40);
  });
  const result = getBuildMetadata({});
  expect(result.applicationVersion).toBe('1.2.3-preview');
  expect(result.shortCommit).toBe('aaaaaaa');
  expect(result.branch).toBe('main');
});
it('supports source archives without Git and does not invent commit identity', () => {
  vi.mocked(execFileSync).mockImplementation(() => {
    throw new Error('no Git');
  });
  const result = getBuildMetadata({});
  expect(result.applicationVersion).toBe('1.0.0');
  expect(result.commit).toBe('unknown');
  expect(result.branch).toBe('unknown');
});
it('uses the current fallback between releases instead of an ancestor tag', () => {
  vi.mocked(execFileSync).mockImplementation((_file, args) => {
    const command = args as string[];
    if (command[0] === 'describe') {
      expect(command).toContain('--exact-match');
      throw new Error('HEAD has no release tag');
    }
    return command.includes('--abbrev-ref') ? 'main' : 'a'.repeat(40);
  });
  expect(getBuildMetadata({}).applicationVersion).toBe('1.0.0');
});
it('honors explicit reproducible Docker/CI stamps', () => {
  const result = getBuildMetadata({
    FLEXGET_APP_VERSION: 'v2.0.0',
    FLEXGET_BUILD_COMMIT: 'b'.repeat(40),
    FLEXGET_BUILD_BRANCH: 'release/2.0',
    FLEXGET_BUILD_DATE: '2026-10-25T00:00:00Z',
  });
  expect(result.applicationVersion).toBe('2.0.0');
  expect(result.buildDate).toBe('2026-10-25T00:00:00Z');
  expect(execFileSync).not.toHaveBeenCalled();
});
