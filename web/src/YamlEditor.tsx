import { forwardRef, useEffect, useImperativeHandle, useRef } from 'react';
import { Box, useTheme } from '@mui/material';
import { basicSetup } from 'codemirror';
import {
  Compartment,
  EditorState,
  StateEffect,
  StateField,
  type ChangeSet,
} from '@codemirror/state';
import { invertedEffects } from '@codemirror/commands';
import { EditorView, keymap } from '@codemirror/view';
import { yaml } from '@codemirror/lang-yaml';
import { oneDark } from '@codemirror/theme-one-dark';
import { setDiagnostics } from '@codemirror/lint';
import { openSearchPanel } from '@codemirror/search';
import type { ConfigurationIssue } from './configurationEditorApi';

// CodeMirror indexes logical newlines as one character. Apply its edits to the
// original text instead of serializing its normalized document. Untouched BOMs,
// CRLF/LF/CR separators and comments therefore remain byte-for-byte intact.
type RawChange = { from: number; to: number; insert: string };

function diagnosticRange(state: EditorState, issue: ConfigurationIssue) {
  if (!issue.line) return null;
  if (issue.line > state.doc.lines) return { from: state.doc.length, to: state.doc.length };
  const line = state.doc.line(Math.max(1, issue.line));
  return { from: line.from, to: line.to };
}

function rawChanges(original: string, changes: ChangeSet): RawChange[] {
  const newline = original.match(/\r\n|\r|\n/)?.[0] ?? '\n';
  let raw = 0,
    logical = 0;
  const edits: RawChange[] = [];
  function offset(position: number) {
    while (logical < position) {
      if (original[raw] === '\r' && original[raw + 1] === '\n') raw++;
      raw++;
      logical++;
    }
    return raw;
  }
  changes.iterChanges((from, to, _fromNew, _toNew, inserted) => {
    const start = offset(from),
      end = offset(to);
    edits.push({ from: start, to: end, insert: inserted.toString().replace(/\n/g, newline) });
  });
  return edits;
}

function applyRawChanges(original: string, edits: readonly RawChange[]): string {
  let copied = 0;
  const parts: string[] = [];
  for (const edit of edits) {
    parts.push(original.slice(copied, edit.from), edit.insert);
    copied = edit.to;
  }
  parts.push(original.slice(copied));
  return parts.join('');
}

function invertRawChanges(original: string, edits: readonly RawChange[]): RawChange[] {
  let delta = 0;
  return edits.map((edit) => {
    const from = edit.from + delta;
    delta += edit.insert.length - (edit.to - edit.from);
    // Detach a deleted substring from the old document's backing string too.
    // Retaining a short slice must not keep an otherwise discarded source alive.
    return {
      from,
      to: from + edit.insert.length,
      insert: original.slice(edit.from, edit.to).split('').join(''),
    };
  });
}

export function applyYamlChanges(original: string, changes: ChangeSet): string {
  return applyRawChanges(original, rawChanges(original, changes));
}

export type YamlEditorHandle = { locate: (issue: ConfigurationIssue) => void; find: () => void };
type Props = {
  value: string;
  disabled: boolean;
  issues: ConfigurationIssue[];
  onChange: (text: string) => void;
  onSave: () => void;
};
const YamlEditor = forwardRef<YamlEditorHandle, Props>(function YamlEditor(props, ref) {
  const parent = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const current = useRef(props);
  current.current = props;
  const appearance = useRef(new Compartment());
  const editing = useRef(new Compartment());
  const theme = useTheme();
  useEffect(() => {
    // Native history retains only replaced raw text and offsets, never a source
    // snapshot. Grouped effects are sequential edits in raw (not CM) offsets.
    const restoreRaw = StateEffect.define<readonly RawChange[]>();
    const rawSource = StateField.define<string>({
      create: () => current.current.value,
      update(value, transaction) {
        const effects = transaction.effects.filter((effect) => effect.is(restoreRaw));
        if (effects.length) {
          for (const effect of effects) value = applyRawChanges(value, effect.value);
          return value;
        }
        return transaction.docChanged ? applyYamlChanges(value, transaction.changes) : value;
      },
    });
    const editor = new EditorView({
      parent: parent.current!,
      state: EditorState.create({
        doc: current.current.value,
        extensions: [
          basicSetup,
          yaml(),
          rawSource,
          invertedEffects.of((transaction) => {
            if (!transaction.docChanged) return [];
            let value = transaction.startState.field(rawSource);
            const effects = transaction.effects.filter((effect) => effect.is(restoreRaw));
            if (!effects.length)
              return [
                restoreRaw.of(invertRawChanges(value, rawChanges(value, transaction.changes))),
              ];
            const inverse = [];
            for (const effect of effects) {
              inverse.unshift(restoreRaw.of(invertRawChanges(value, effect.value)));
              value = applyRawChanges(value, effect.value);
            }
            return inverse;
          }),
          appearance.current.of([]),
          editing.current.of([]),
          EditorView.contentAttributes.of({
            'aria-label': 'YAML configuration',
            'aria-describedby': 'yaml-editor-help',
            spellcheck: 'false',
            autocapitalize: 'off',
            autocomplete: 'off',
          }),
          keymap.of([
            {
              key: 'Mod-s',
              run: () => {
                current.current.onSave();
                return true;
              },
            },
          ]),
          EditorView.updateListener.of((update) => {
            if (!update.docChanged) return;
            current.current.onChange(update.state.field(rawSource));
          }),
        ],
      }),
    });
    view.current = editor;
    return () => {
      view.current = null;
      editor.destroy();
    };
  }, []);
  useEffect(() => {
    const editor = view.current;
    if (!editor) return;
    editor.dispatch({
      effects: [
        appearance.current.reconfigure([
          EditorView.theme(
            {
              '&': {
                height: '100%',
                color: theme.palette.text.primary,
                backgroundColor: theme.palette.background.paper,
              },
              '.cm-scroller': {
                overflow: 'auto',
                fontFamily: 'ui-monospace, SFMono-Regular, Consolas, monospace',
                fontSize: '14px',
              },
              '.cm-content': { minHeight: '100%', padding: '12px 0' },
              '.cm-gutters': {
                backgroundColor: theme.palette.background.default,
                color: theme.palette.text.secondary,
                borderColor: theme.palette.divider,
              },
              '.cm-panels': {
                backgroundColor: theme.palette.background.paper,
                color: theme.palette.text.primary,
              },
              '.cm-search input, .cm-search button': {
                color: theme.palette.text.primary,
                backgroundColor: theme.palette.background.default,
              },
              '.cm-diagnostic': { fontFamily: theme.typography.fontFamily! },
            },
            { dark: theme.palette.mode === 'dark' },
          ),
          ...(theme.palette.mode === 'dark' ? [oneDark] : []),
        ]),
        editing.current.reconfigure([
          EditorState.readOnly.of(props.disabled),
          EditorView.editable.of(!props.disabled),
        ]),
      ],
    });
  }, [theme, props.disabled]);
  useEffect(() => {
    const editor = view.current;
    if (!editor) return;
    const diagnostics = props.issues.flatMap((issue) => {
      const range = diagnosticRange(editor.state, issue);
      return range ? [{ ...range, severity: 'error' as const, message: issue.message }] : [];
    });
    editor.dispatch(setDiagnostics(editor.state, diagnostics));
  }, [props.issues]);
  useImperativeHandle(
    ref,
    () => ({
      find() {
        if (view.current) openSearchPanel(view.current);
      },
      locate(issue) {
        const editor = view.current;
        if (!editor) return;
        const range = diagnosticRange(editor.state, issue);
        if (!range) return;
        const position = Math.min(range.to, range.from + Math.max(0, (issue.column ?? 1) - 1));
        editor.dispatch({
          selection: { anchor: position },
          effects: EditorView.scrollIntoView(position, { y: 'center' }),
        });
        editor.focus();
      },
    }),
    [],
  );
  return (
    <Box
      ref={parent}
      sx={{
        height: 'clamp(320px, 58vh, 900px)',
        minHeight: 240,
        resize: 'vertical',
        overflow: 'hidden',
        border: 1,
        borderColor: 'divider',
        borderRadius: 1,
        '& .cm-editor': { height: '100%' },
        '& .cm-search': { whiteSpace: 'normal' },
      }}
    />
  );
});
export default YamlEditor;
