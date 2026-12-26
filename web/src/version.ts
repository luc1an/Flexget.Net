export type BuildInformation = {
  applicationVersion: string;
  commit: string;
  shortCommit: string;
  branch: string;
  buildDate: string | null;
  upstreamReferenceVersion: string;
};
declare const __BUILD_METADATA__: BuildInformation;
export const frontendBuild: Readonly<BuildInformation> = Object.freeze(__BUILD_METADATA__);
export function buildsDiffer(frontend: BuildInformation, backend: BuildInformation): boolean {
  return (
    frontend.applicationVersion !== backend.applicationVersion ||
    frontend.upstreamReferenceVersion !== backend.upstreamReferenceVersion ||
    (frontend.commit !== 'unknown' &&
      backend.commit !== 'unknown' &&
      frontend.commit !== backend.commit)
  );
}
