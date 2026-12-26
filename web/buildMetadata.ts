import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const properties = readFileSync(resolve(root, 'Version.props'), 'utf8');
const property = (key: string) => properties.match(new RegExp(`<${key}>([^<]+)</${key}>`))![1];
function git(...args: string[]): string {
  try { return execFileSync('git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim(); }
  catch { return 'unknown'; }
}
export function getBuildMetadata(env: NodeJS.ProcessEnv = process.env) {
  const version = (env.FLEXGET_APP_VERSION || git('describe', '--tags', '--exact-match', '--match', 'v[0-9]*', '--match', '[0-9]*')).replace(/^v/, '');
  const commit = env.FLEXGET_BUILD_COMMIT || git('rev-parse', 'HEAD');
  const branch = env.FLEXGET_BUILD_BRANCH || git('rev-parse', '--abbrev-ref', 'HEAD');
  const date = env.FLEXGET_BUILD_DATE || new Date().toISOString().replace(/\.\d{3}Z$/, 'Z');
  const safeCommit = /^[0-9a-f]{40}([0-9a-f]{24})?$/.test(commit) ? commit : 'unknown';
  return {
    applicationVersion: /^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$/.test(version) ? version : property('ApplicationVersionFallback'),
    commit: safeCommit, shortCommit: safeCommit === 'unknown' ? safeCommit : safeCommit.slice(0, 7),
    branch: /^[A-Za-z0-9._/-]{1,128}$/.test(branch) ? branch : 'unknown',
    buildDate: /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(date) && Number.isFinite(Date.parse(date)) ? date : null,
    upstreamReferenceVersion: property('UpstreamReferenceVersion'),
  };
}
