import { useCallback, useContext, useEffect, useRef, useState } from 'react';
import {
  Alert,
  Box,
  Button,
  Chip,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Stack,
  Typography,
} from '@mui/material';
import { useBlocker } from 'react-router-dom';
import YamlEditor, { type YamlEditorHandle } from './YamlEditor';
import { SignOutGuardContext } from './AuthGate';
import {
  configurationEditorApi,
  ConfigurationRequestError,
  type ActiveConfiguration,
  type ConfigurationValidation,
} from './configurationEditorApi';

export default function ConfigurationEditor() {
  const [loaded, setLoaded] = useState<ActiveConfiguration | null>(null);
  const [text, setText] = useState('');
  const [baseline, setBaseline] = useState('');
  const [editorKey, setEditorKey] = useState(0);
  const [busy, setBusy] = useState<'load' | 'validate' | 'save' | null>('load');
  const [report, setReport] = useState<ConfigurationValidation | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState<string | null>(null);
  const [reloadPrompt, setReloadPrompt] = useState(false);
  const [denied, setDenied] = useState(false);
  const [signOutAction, setSignOutAction] = useState<(() => void) | null>(null);
  const registerSignOutGuard = useContext(SignOutGuardContext);
  const editor = useRef<YamlEditorHandle>(null);
  const pending = useRef(false);
  const request = useRef<AbortController | null>(null);
  const dirty = loaded !== null && text !== baseline;
  const protectChanges = dirty || busy === 'save';
  const blocker = useBlocker(protectChanges);
  useEffect(
    () =>
      registerSignOutGuard((proceed) => {
        if (!protectChanges) return false;
        setSignOutAction(() => proceed);
        return true;
      }),
    [registerSignOutGuard, protectChanges],
  );
  useEffect(() => {
    if (!protectChanges) return;
    const warn = (event: BeforeUnloadEvent) => {
      event.preventDefault();
      event.returnValue = '';
    };
    window.addEventListener('beforeunload', warn);
    return () => window.removeEventListener('beforeunload', warn);
  }, [protectChanges]);
  function keepEditing() {
    setSignOutAction(null);
    if (blocker.state === 'blocked') blocker.reset();
  }
  function leaveEditor() {
    if (signOutAction) {
      setSignOutAction(null);
      if (blocker.state === 'blocked') blocker.reset();
      signOutAction();
    } else if (blocker.state === 'blocked') blocker.proceed();
  }
  const failure = useCallback((e: unknown) => {
    setError(
      e instanceof ConfigurationRequestError
        ? e.message
        : 'Request failed. Check your connection and retry; your editor text has been kept.',
    );
    if (e instanceof ConfigurationRequestError && (e.status === 401 || e.status === 403))
      setDenied(true);
  }, []);
  const load = useCallback(async () => {
    if (pending.current) return;
    pending.current = true;
    const controller = new AbortController();
    request.current = controller;
    setBusy('load');
    setError(null);
    setSuccess(null);
    try {
      const value = await configurationEditorApi.load(controller.signal);
      if (controller.signal.aborted) return;
      setLoaded(value);
      setText(value.yaml);
      setBaseline(value.yaml);
      setReport(null);
      setDenied(false);
      setEditorKey((key) => key + 1);
    } catch (e) {
      if (!controller.signal.aborted) failure(e);
    } finally {
      if (request.current === controller) {
        pending.current = false;
        if (!controller.signal.aborted) setBusy(null);
      }
    }
  }, [failure]);
  useEffect(() => {
    void load();
    return () => {
      request.current?.abort();
      pending.current = false;
    };
  }, [load]);
  async function submit(save: boolean) {
    if (pending.current || !loaded || denied || (save && !loaded.saveEnabled)) return;
    pending.current = true;
    const controller = new AbortController();
    request.current = controller;
    const submitted = text;
    setBusy(save ? 'save' : 'validate');
    setError(null);
    setSuccess(null);
    setReport(null);
    try {
      const result = await configurationEditorApi.submit(submitted, save, controller.signal);
      if (controller.signal.aborted) return;
      setReport(result.validation);
      if (result.saved) {
        setBaseline(submitted);
        setSuccess('Configuration saved and activated. Subsequent reads use this YAML.');
      } else if (result.validation.valid)
        setSuccess(
          'Structural validation passed. Full upstream compatibility and task execution are not guaranteed.',
        );
    } catch (e) {
      if (!controller.signal.aborted) {
        failure(e);
        if (e instanceof ConfigurationRequestError && e.saveUnavailable)
          setLoaded({ ...loaded, saveEnabled: false });
      }
    } finally {
      if (request.current === controller) {
        pending.current = false;
        if (!controller.signal.aborted) setBusy(null);
      }
    }
  }
  return (
    <Stack spacing={2}>
      <Box>
        <Typography variant="h5" component="h2">
          Configuration Editor
        </Typography>
        <Typography color="text.secondary">
          Edit, validate and save the active YAML configuration. Saving activates it without
          restarting the application.
        </Typography>
      </Box>
      <Alert severity="warning">
        Configuration may contain passwords, API tokens and other credentials. Keep this page
        private.
      </Alert>
      {loaded && !loaded.saveEnabled && (
        <Alert severity="info">
          Saving is unavailable because private managed source storage is not enabled. Mounted
          configuration is read only; you can still edit and validate text here.
        </Alert>
      )}
      {error && <Alert severity="error">{error}</Alert>}
      {success && <Alert severity="success">{success}</Alert>}
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
        <Button
          variant="outlined"
          disabled={!loaded || busy !== null || denied}
          onClick={() => void submit(false)}
        >
          Validate
        </Button>
        <Button
          variant="contained"
          disabled={!loaded?.saveEnabled || busy !== null || denied}
          onClick={() => void submit(true)}
        >
          {busy === 'save' ? 'Saving configuration…' : 'Save Configuration'}
        </Button>
        <Button
          disabled={busy !== null}
          onClick={() => {
            if (dirty) setReloadPrompt(true);
            else void load();
          }}
        >
          Reload
        </Button>
        <Button disabled={!loaded || busy !== null} onClick={() => editor.current?.find()}>
          Find / replace
        </Button>
        {dirty && <Chip label="Unsaved changes" color="warning" size="small" />}
        {busy && (
          <CircularProgress
            size={20}
            aria-label={
              busy === 'load'
                ? 'Loading configuration'
                : busy === 'save'
                  ? 'Saving configuration'
                  : 'Validating configuration'
            }
          />
        )}
      </Stack>
      {loaded && (
        <>
          <Typography id="yaml-editor-help" variant="caption" color="text.secondary">
            YAML · Up to 1 MiB UTF-8. Use Ctrl/Cmd+F to find, Ctrl/Cmd+Z to undo, Ctrl/Cmd+S to
            save. Find / replace opens the replace controls.
          </Typography>
          <YamlEditor
            key={editorKey}
            ref={editor}
            value={text}
            disabled={busy !== null || denied}
            issues={report?.errors ?? []}
            onChange={(value) => {
              setText(value);
              setReport(null);
              setSuccess(null);
            }}
            onSave={() => void submit(true)}
          />
        </>
      )}
      {report && (
        <Stack spacing={1} aria-label="Configuration validation report">
          {!report.valid && (
            <Alert severity="error">
              {report.yamlValid === false
                ? 'YAML syntax is invalid.'
                : report.yamlValid === true
                  ? 'YAML syntax passed, but task/template structure was rejected.'
                  : 'Configuration validation could not complete.'}
            </Alert>
          )}
          {[...report.errors, ...report.warnings].map((issue, index) => (
            <Alert key={index} severity={index < report.errors.length ? 'error' : 'warning'}>
              {issue.message}
              {issue.line !== null && (
                <>
                  {' '}
                  Line {issue.line}
                  {issue.column !== null && `, column ${issue.column}`}.
                  <Button size="small" onClick={() => editor.current?.locate(issue)}>
                    Go to line {issue.line}
                  </Button>
                </>
              )}
            </Alert>
          ))}
          <Typography variant="caption" color="text.secondary">
            {report.validationScope}. {report.taskCount} tasks discovered. Saving does not grant
            execution or scheduling authorization.
          </Typography>
        </Stack>
      )}
      <Dialog
        open={reloadPrompt}
        onClose={() => setReloadPrompt(false)}
        aria-labelledby="reload-configuration-title"
      >
        <DialogTitle id="reload-configuration-title">Discard unsaved changes?</DialogTitle>
        <DialogContent>
          Reload fetches the active YAML from the server. Your edits are replaced only if loading
          succeeds.
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setReloadPrompt(false)}>Keep editing</Button>
          <Button
            onClick={() => {
              setReloadPrompt(false);
              void load();
            }}
          >
            Discard and reload
          </Button>
        </DialogActions>
      </Dialog>
      <Dialog
        open={blocker.state === 'blocked' || signOutAction !== null}
        onClose={keepEditing}
        aria-labelledby="leave-configuration-title"
      >
        <DialogTitle id="leave-configuration-title">
          {signOutAction ? 'Sign out of Configuration Editor?' : 'Leave Configuration Editor?'}
        </DialogTitle>
        <DialogContent>
          {busy === 'save'
            ? 'A save is in progress and may already have activated. Leaving will discard the editor text.'
            : 'Your unsaved changes will be discarded.'}
        </DialogContent>
        <DialogActions>
          <Button onClick={keepEditing}>Keep editing</Button>
          <Button onClick={leaveEditor}>
            {signOutAction ? 'Sign out and leave' : 'Leave editor'}
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  );
}
