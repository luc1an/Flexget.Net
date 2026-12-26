import type { ConfigurationValidation } from '../src/configurationEditorApi';
export const source =
  '\uFEFF# Keep credentials private\r\ntasks:\r\n  demo: {seen: false} # keep comment\r\n';
export const configuration = { yaml: source, saveEnabled: true, maxConfigurationBytes: 1048576 };
export const validation: ConfigurationValidation = {
  valid: true,
  yamlValid: true,
  taskCount: 1,
  errors: [],
  warnings: [
    {
      code: 'partial-validation',
      category: 'compatibility',
      message:
        'Plugin schemas and full upstream FlexGet compatibility are not validated. Saving does not authorize execution.',
      line: null,
      column: null,
    },
  ],
  validationScope: 'FlexGet.NET structural subset; upstream schema unverified',
};
export const invalid: ConfigurationValidation = {
  ...validation,
  valid: false,
  yamlValid: false,
  taskCount: 0,
  warnings: [],
  errors: [
    {
      code: 'yaml-syntax',
      category: 'syntax',
      message: 'Check YAML indentation, quoting and mapping/sequence delimiters at this location.',
      line: 3,
      column: 4,
    },
  ],
};
