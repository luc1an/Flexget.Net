import { createRef } from 'react';
import { act, cleanup, fireEvent, render } from '@testing-library/react';
import { ThemeProvider } from '@mui/material';
import { EditorView } from '@codemirror/view';
import {
  historyField,
  isolateHistory,
  redo,
  undo,
  insertNewlineAndIndent,
  undoDepth,
} from '@codemirror/commands';
import { Transaction } from '@codemirror/state';
import { forEachDiagnostic } from '@codemirror/lint';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import YamlEditor, { type YamlEditorHandle } from '../src/YamlEditor';
import { makeTheme } from '../src/theme';
import { invalid } from './configuration-editor-fixtures';

beforeEach(() => {
  // jsdom has no layout engine; behavior still uses the real CodeMirror state,
  // transactions, history, diagnostics and search UI.
  Object.defineProperty(Range.prototype, 'getClientRects', { configurable: true, value: () => [] });
  Object.defineProperty(Range.prototype, 'getBoundingClientRect', {
    configurable: true,
    value: () => new DOMRect(),
  });
});
afterEach(() => cleanup());
function show(value: string, issues = invalid.errors.slice(0, 0)) {
  const onChange = vi.fn(),
    onSave = vi.fn(),
    ref = createRef<YamlEditorHandle>();
  const rendered = render(
    <ThemeProvider theme={makeTheme('light')}>
      <YamlEditor
        ref={ref}
        value={value}
        issues={issues}
        disabled={false}
        onChange={onChange}
        onSave={onSave}
      />
    </ThemeProvider>,
  );
  const view = EditorView.findFromDOM(rendered.container.querySelector('.cm-editor')!)!;
  return { ...rendered, view, onChange, onSave, ref };
}
it('uses line numbers, real YAML highlighting, search/replace, and standard save shortcut', async () => {
  const { view, container, ref, onSave } = show('tasks:\n  demo: {seen: false}\n');
  expect(container.querySelector('.cm-lineNumbers')).toBeTruthy();
  expect(container.querySelector('.cm-line span')).toBeTruthy();
  act(() => ref.current!.find());
  expect(container.querySelector('input[name="search"]')).toBeTruthy();
  expect(container.querySelector('input[name="replace"]')).toBeTruthy();
  fireEvent.keyDown(view.contentDOM, { key: 's', code: 'KeyS', ctrlKey: true });
  expect(onSave).toHaveBeenCalledOnce();
});
it('preserves BOM, untouched mixed line endings and comments through edits, undo and redo', () => {
  const original = '\uFEFF# comment\r\ntasks:\n  demo: {}\r# last\n';
  const { view, onChange } = show(original);
  expect(onChange).not.toHaveBeenCalled();
  const line = view.state.doc.line(3);
  act(() =>
    view.dispatch({
      changes: { from: line.from + 2, to: line.from + 6, insert: 'edited' },
      annotations: isolateHistory.of('full'),
    }),
  );
  expect(onChange).toHaveBeenLastCalledWith(original.replace('demo', 'edited'));
  act(() => undo(view));
  expect(onChange).toHaveBeenLastCalledWith(original);
  act(() => redo(view));
  expect(onChange).toHaveBeenLastCalledWith(original.replace('demo', 'edited'));
});
it('restores original separators when undoing and redoing a multiline replacement', () => {
  const original = '# comment\r\ntasks:\n  demo: {}\r\n';
  const { view, onChange } = show(original);
  act(() =>
    view.dispatch({
      changes: {
        from: view.state.doc.line(2).from,
        to: view.state.doc.length,
        insert: 'tasks:\n  new: {}\n',
      },
      annotations: isolateHistory.of('full'),
    }),
  );
  const edited = '# comment\r\ntasks:\r\n  new: {}\r\n';
  expect(onChange).toHaveBeenLastCalledWith(edited);
  act(() => undo(view));
  expect(onChange).toHaveBeenLastCalledWith(original);
  act(() => redo(view));
  expect(onChange).toHaveBeenLastCalledWith(edited);
});
it('retains mixed separators through grouped typing undo/redo', () => {
  const original = 'tasks:\r\n  demo: {}\n';
  const { view, onChange } = show(original);
  act(() => {
    view.dispatch({ changes: { from: 0, insert: '#' }, userEvent: 'input.type' });
    view.dispatch({ changes: { from: 1, insert: ' ' }, userEvent: 'input.type' });
  });
  act(() => undo(view));
  expect(onChange).toHaveBeenLastCalledWith(original);
  act(() => redo(view));
  expect(onChange).toHaveBeenLastCalledWith('# ' + original);
});
it('automatically indents a new YAML line', () => {
  const { view, onChange } = show('tasks:\n  demo:');
  act(() => {
    view.dispatch({ selection: { anchor: view.state.doc.length } });
    insertNewlineAndIndent(view);
  });
  expect(onChange).toHaveBeenLastCalledWith('tasks:\n  demo:\n  ');
});
it('marks backend syntax errors and navigates to their line and column', () => {
  const { view, container, ref } = show('tasks:\n  demo:\n    broken: [\n', invalid.errors);
  expect(container.querySelector('.cm-lintRange-error')).toBeTruthy();
  act(() => ref.current!.locate(invalid.errors[0]));
  expect(view.state.selection.main.head).toBe(view.state.doc.line(3).from + 3);
});
it('does not rewrite a large YAML document when mounted', () => {
  const original = '# comments and formatting\r\n'.repeat(30000) + 'tasks: {}\r\n';
  const { view, onChange } = show(original);
  expect(view.state.doc.lines).toBe(30002);
  expect(onChange).not.toHaveBeenCalled();
});

it.each(['tasks: {broken: [', '\uFEFF# keep\r\ntasks: {broken: [\r\n'])(
  'marks and navigates beyond-EOF diagnostics without changing YAML: %j',
  (original) => {
    const issue = { ...invalid.errors[0], line: 20, column: 100 };
    const { view, container, ref, onChange } = show(original, [issue]);
    const locations: { from: number; to: number; message: string }[] = [];
    forEachDiagnostic(view.state, (diagnostic, from, to) => {
      locations.push({ from, to, message: diagnostic.message });
    });
    expect(locations).toEqual([
      { from: view.state.doc.length, to: view.state.doc.length, message: issue.message },
    ]);
    expect(container.querySelector('.cm-lintPoint-error')).toBeTruthy();
    act(() => ref.current!.locate(issue));
    expect(view.state.selection.main.head).toBe(view.state.doc.length);
    expect(view.hasFocus).toBe(true);
    expect(issue).toEqual({ ...invalid.errors[0], line: 20, column: 100 });
    expect(onChange).not.toHaveBeenCalled();
  },
);

it('retains only incremental raw edits for 300 transactions on a large document', () => {
  const original =
    '\uFEFF' +
    '# synthetic YAML comments\r\n# retain mixed separators\n'.repeat(6000) +
    'tasks: {}\r';
  expect(original.length).toBeGreaterThan(270000);
  const { view, onChange } = show(original);
  let latest = original;
  onChange.mockImplementation((value) => {
    latest = value;
  });
  act(() => {
    for (let i = 0; i < 300; i++) {
      view.dispatch({
        changes: { from: view.state.doc.length, insert: 'x' },
        userEvent: 'input.type',
        annotations: Transaction.time.of(1),
      });
      // Do not let the test spy itself retain 300 complete callback arguments.
      onChange.mockClear();
    }
  });
  expect(latest).toBe(original + 'x'.repeat(300));
  expect(undoDepth(view.state)).toBe(1); // Native grouping remains in control.
  function assertCompactHistory(maximumInsertedText: number) {
    // Inspect the actual retained effects in the pinned CM history field, not
    // a counter maintained by our implementation or a variable heap reading.
    const history = view.state.field(historyField) as {
      done: { effects: { value: unknown }[] }[];
      undone: { effects: { value: unknown }[] }[];
    };
    const payloads = [...history.done, ...history.undone].flatMap((event) =>
      event.effects.map((effect) => effect.value),
    );
    expect(payloads).toHaveLength(300);
    let insertedCharacters = 0;
    for (const payload of payloads) {
      expect(Array.isArray(payload)).toBe(true);
      for (const edit of payload as { from: number; to: number; insert: string }[]) {
        expect(Object.keys(edit).sort()).toEqual(['from', 'insert', 'to']);
        expect(Number.isInteger(edit.from) && Number.isInteger(edit.to)).toBe(true);
        expect(typeof edit.insert).toBe('string');
        insertedCharacters += edit.insert.length;
      }
    }
    expect(insertedCharacters).toBeLessThanOrEqual(maximumInsertedText);
    expect(JSON.stringify(payloads).length).toBeLessThan(20000);
  }
  assertCompactHistory(0); // Inverse insertions store offsets with empty text.
  act(() => {
    expect(undo(view)).toBe(true);
  });
  expect(latest).toBe(original);
  assertCompactHistory(300); // Redo retains the 300 inserted characters only.
  act(() => {
    expect(redo(view)).toBe(true);
  });
  expect(latest).toBe(original + 'x'.repeat(300));
  assertCompactHistory(0);
}, 20000);

it('preserves undo across theme, diagnostics and read-only reconfiguration', () => {
  const original = '\uFEFF# comment\r\ntasks:\n  demo: {}\r\n';
  const { view, onChange, rerender } = show(original);
  act(() =>
    view.dispatch({
      changes: {
        from: view.state.doc.line(2).from,
        to: view.state.doc.length,
        insert: 'tasks:\n  edited: {}\n',
      },
      annotations: isolateHistory.of('full'),
    }),
  );
  const edited = onChange.mock.lastCall![0];
  rerender(
    <ThemeProvider theme={makeTheme('dark')}>
      <YamlEditor
        value={edited}
        disabled={true}
        issues={invalid.errors}
        onChange={onChange}
        onSave={() => {}}
      />
    </ThemeProvider>,
  );
  expect(undoDepth(view.state)).toBe(1);
  rerender(
    <ThemeProvider theme={makeTheme('light')}>
      <YamlEditor
        value={edited}
        disabled={false}
        issues={[]}
        onChange={onChange}
        onSave={() => {}}
      />
    </ThemeProvider>,
  );
  act(() => {
    expect(undo(view)).toBe(true);
  });
  expect(onChange).toHaveBeenLastCalledWith(original);
  act(() => {
    expect(redo(view)).toBe(true);
  });
  expect(onChange).toHaveBeenLastCalledWith(edited);
});

it('inverts multiple raw ranges and grouped replacements in the correct order', () => {
  const original = '\uFEFF# first\r\ntasks:\n  demo: {}\r# last\n';
  const { view, onChange } = show(original);
  act(() => {
    view.dispatch({
      changes: [
        { from: 1, to: 3, insert: '# hi\n' },
        {
          from: view.state.doc.line(3).from,
          to: view.state.doc.line(4).from,
          insert: '  renamed: {}\n',
        },
      ],
      annotations: isolateHistory.of('full'),
    });
  });
  const edited = onChange.mock.lastCall![0];
  act(() => undo(view));
  expect(onChange).toHaveBeenLastCalledWith(original);
  act(() => redo(view));
  expect(onChange).toHaveBeenLastCalledWith(edited);
});
