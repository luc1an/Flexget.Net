import { useId, useState } from 'react';
import { Button, Dialog, DialogActions, DialogContent, DialogTitle } from '@mui/material';
import ManualTorrentAdd, { type ManualSimulationEntry } from './ManualTorrentAdd';

/** Keep the workflow mounted until the operator has reviewed its receipt. */
export function ManualTorrentDialog({
  open,
  onClose,
  onSubmitted,
  simulationEntry,
}: {
  open: boolean;
  onClose: () => void;
  onSubmitted?: () => void;
  simulationEntry?: ManualSimulationEntry;
}) {
  const titleId = useId();
  const [busy, setBusy] = useState(false);
  const [submitted, setSubmitted] = useState(false);
  return (
    <Dialog
      open={open}
      fullWidth
      maxWidth="md"
      onClose={busy ? undefined : onClose}
      aria-labelledby={titleId}
    >
      <DialogTitle id={titleId}>
        {simulationEntry ? 'Review manual download' : 'Add Torrent'}
      </DialogTitle>
      <DialogContent>
        {open && (
          <ManualTorrentAdd
            simulationEntry={simulationEntry}
            onBusyChange={setBusy}
            onSubmitted={() => {
              setSubmitted(true);
              onSubmitted?.();
            }}
          />
        )}
      </DialogContent>
      <DialogActions>
        <Button disabled={busy} onClick={onClose}>
          {submitted ? 'Done' : 'Close'}
        </Button>
      </DialogActions>
    </Dialog>
  );
}

export function ManualTorrentButton({ onSubmitted }: { onSubmitted?: () => void }) {
  const [open, setOpen] = useState(false);
  return (
    <>
      <Button variant="contained" onClick={() => setOpen(true)}>
        Add Torrent
      </Button>
      {open && (
        <ManualTorrentDialog open onClose={() => setOpen(false)} onSubmitted={onSubmitted} />
      )}
    </>
  );
}
