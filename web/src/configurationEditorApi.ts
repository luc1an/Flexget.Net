export type ConfigurationIssue = {
  code: string;
  category: string;
  message: string;
  line: number | null;
  column: number | null;
};
export type ConfigurationValidation = {
  valid: boolean;
  yamlValid: boolean | null;
  taskCount: number;
  errors: ConfigurationIssue[];
  warnings: ConfigurationIssue[];
  validationScope: string;
};
export type ActiveConfiguration = {
  yaml: string;
  saveEnabled: boolean;
  maxConfigurationBytes: number;
};

// Fixed messages only. Never display an arbitrary response/error body next to
// credential-bearing YAML, even if a proxy returns an unexpected response.
export class ConfigurationRequestError extends Error {
  constructor(
    public status: number,
    public saveUnavailable = false,
  ) {
    super(
      status === 401 || status === 403
        ? 'Your session has expired or access was denied. Sign in again, then retry.'
        : status === 400
          ? 'Security validation failed. Refresh your session and retry.'
          : status === 409
            ? 'Another configuration save or source upload is in progress. Retry when it finishes.'
            : status === 413
              ? 'Configuration exceeds the 1 MiB UTF-8 limit.'
              : status === 415
                ? 'The server did not accept the YAML text encoding.'
                : status === 422
                  ? 'Configuration could not be activated with the current SQLite snapshot. The previous configuration remains active.'
                  : 'Configuration is unavailable. Check your connection and managed source storage, then retry.',
    );
  }
}

const scope = 'FlexGet.NET structural subset; upstream schema unverified';
const issueMessages: Record<string, string> = {
  'configuration-too-large': 'Configuration exceeds the 1 MiB UTF-8 limit.',
  'yaml-syntax':
    'Check YAML indentation, quoting and mapping/sequence delimiters at this location.',
  'invalid-utf8': 'Configuration must contain valid UTF-8 text.',
  'configuration-structure':
    'Use a single YAML mapping with valid task/plugin keys. Duplicate keys, unsafe tags, cyclic aliases and excessive depth or node counts are rejected.',
  'task-template-invalid':
    'Check task/template mappings, references and merge conflicts; template expansion must remain within supported limits.',
  'partial-validation':
    'Plugin schemas and full upstream FlexGet compatibility are not validated. Saving does not authorize execution.',
  'unsupported-functionality':
    'Some plugins, root sections or template constructs are not evaluated by FlexGet.NET. Existing readiness and execution checks still apply.',
  'variables-unresolved':
    'Upstream variable expressions remain literal text. FlexGet.NET does not substitute variables or load variable files or database values.',
};
function record(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}
function count(value: unknown): value is number {
  return Number.isSafeInteger(value) && (value as number) >= 0;
}
function issues(value: unknown): ConfigurationIssue[] {
  if (!Array.isArray(value) || value.length > 100) throw new ConfigurationRequestError(0);
  return value.map((item: unknown) => {
    if (
      !record(item) ||
      typeof item.code !== 'string' ||
      !Object.hasOwn(issueMessages, item.code) ||
      typeof item.category !== 'string' ||
      !['limit', 'syntax', 'encoding', 'structure', 'compatibility'].includes(item.category) ||
      ![item.line, item.column].every((v) => v == null || (count(v) && v > 0))
    )
      throw new ConfigurationRequestError(0);
    return {
      code: item.code,
      category: item.category,
      message: issueMessages[item.code],
      line: (item.line as number | null) ?? null,
      column: (item.column as number | null) ?? null,
    };
  });
}
function report(value: unknown): ConfigurationValidation {
  if (
    !record(value) ||
    typeof value.valid !== 'boolean' ||
    !(value.yamlValid === null || typeof value.yamlValid === 'boolean') ||
    !count(value.taskCount) ||
    value.validationScope !== scope
  )
    throw new ConfigurationRequestError(0);
  const result = {
    valid: value.valid,
    yamlValid: value.yamlValid,
    taskCount: value.taskCount,
    errors: issues(value.errors),
    warnings: issues(value.warnings),
    validationScope: scope,
  };
  if (result.valid !== (result.errors.length === 0)) throw new ConfigurationRequestError(0);
  return result;
}
async function json(response: Response): Promise<unknown> {
  try {
    return await response.json();
  } catch {
    throw new ConfigurationRequestError(0);
  }
}
const path = '/api/management/configuration';
export const configurationEditorApi = {
  async load(signal?: AbortSignal): Promise<ActiveConfiguration> {
    const response = await fetch(path, {
      signal,
      cache: 'no-store',
      credentials: 'same-origin',
      headers: { Accept: 'application/json' },
    });
    if (!response.ok) throw new ConfigurationRequestError(response.status);
    const value = await json(response);
    if (
      !record(value) ||
      typeof value.yaml !== 'string' ||
      typeof value.saveEnabled !== 'boolean' ||
      value.maxConfigurationBytes !== 1048576
    )
      throw new ConfigurationRequestError(0);
    return {
      yaml: value.yaml,
      saveEnabled: value.saveEnabled,
      maxConfigurationBytes: value.maxConfigurationBytes,
    };
  },
  async submit(
    yaml: string,
    save: boolean,
    signal?: AbortSignal,
  ): Promise<{ saved: boolean; validation: ConfigurationValidation }> {
    const csrfResponse = await fetch('/api/auth/csrf', {
      signal,
      cache: 'no-store',
      credentials: 'same-origin',
    });
    if (!csrfResponse.ok) throw new ConfigurationRequestError(csrfResponse.status);
    const csrf = await json(csrfResponse);
    if (!record(csrf) || typeof csrf.token !== 'string' || !csrf.token)
      throw new ConfigurationRequestError(400);
    const response = await fetch(save ? path : path + '/validate', {
      method: save ? 'PUT' : 'POST',
      signal,
      cache: 'no-store',
      credentials: 'same-origin',
      headers: {
        Accept: 'application/json',
        'Content-Type': 'text/plain; charset=utf-8',
        'X-CSRF-TOKEN': csrf.token,
      },
      body: yaml,
    });
    if (response.status === 422) {
      const value = await json(response);
      if (record(value) && typeof value.valid === 'boolean') {
        const validation = report(value);
        if (validation.valid) throw new ConfigurationRequestError(0);
        return { saved: false, validation };
      }
      throw new ConfigurationRequestError(422);
    }
    if (!response.ok) {
      let unavailable = false;
      if (save && response.status === 503) {
        const value = await json(response);
        unavailable =
          record(value) &&
          value.detail ===
            'Private managed source storage is not enabled; mounted configuration is read only.';
      }
      throw new ConfigurationRequestError(response.status, unavailable);
    }
    const value = await json(response);
    if (!save) return { saved: false, validation: report(value) };
    if (!record(value) || value.saved !== true || !count(value.taskCount))
      throw new ConfigurationRequestError(0);
    const validation = report(value.validation);
    if (!validation.valid || value.taskCount !== validation.taskCount)
      throw new ConfigurationRequestError(0);
    return { saved: true, validation };
  },
};
