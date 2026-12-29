import { useEffect, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { AlertCircle, Loader2 } from 'lucide-react';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { Button } from '@/components/ui/button';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { startSplitImport } from '@/services/splitImportService';

// `batch.storedText`: what the server kept of the file (StoredFileText)
const EXPLANATIONS = {
  Good: 'The file you uploaded will be read again, so you don’t need to choose it.',
  WithoutColumns:
    'The copy kept from your upload usually works, but it lost the PDF’s column spacing, so when a runner is missing a split their other times can end up in the wrong column. The original PDF avoids that.',
  None: 'This file was uploaded before the site kept a copy, so choose it again here.',
};

/** Starts reading split times for a saved upload's results, then opens the review page. */
export default function AddSplitsDialog({ batch, onClose }) {
  const navigate = useNavigate();
  const [file, setFile] = useState(null);
  const [starting, setStarting] = useState(false);
  const [error, setError] = useState(null);

  useEffect(() => {
    setFile(null);
    setError(null);
  }, [batch]);

  const start = async () => {
    setStarting(true);
    setError(null);
    try {
      const { uploadBatchId } = await startSplitImport(batch.uploadBatchId, file);
      navigate(`/admin/results/add-splits?batch=${uploadBatchId}`);
    } catch (e) {
      setError(e.message);
    } finally {
      setStarting(false);
    }
  };

  const storedText = batch?.storedText;

  return (
    <Dialog open={!!batch} onOpenChange={(open) => !open && !starting && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Add split times</DialogTitle>
          <DialogDescription>
            Reads {batch?.fileName} for split times and matches them to the saved {batch?.raceName} results.
            If the file also covers that year&rsquo;s other courses, they&rsquo;re included. You review them before anything is saved. Places, finish times and points don&rsquo;t change.
          </DialogDescription>
        </DialogHeader>

        <p className="text-sm">{EXPLANATIONS[storedText]}</p>

        {storedText !== 'Good' && (
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="splitsFile">Original file{storedText === 'WithoutColumns' && ' (recommended)'}</Label>
            <Input
              id="splitsFile"
              type="file"
              accept=".pdf,.csv,.xlsx,.xls"
              disabled={starting}
              onChange={(e) => setFile(e.target.files[0] ?? null)}
            />
          </div>
        )}

        {error && (
          <Alert variant="destructive">
            <AlertCircle />
            <AlertDescription>{error}</AlertDescription>
          </Alert>
        )}

        <DialogFooter>
          <Button variant="outline" onClick={onClose} disabled={starting}>Cancel</Button>
          <Button onClick={start} disabled={starting || (storedText === 'None' && !file)}>
            {starting && <Loader2 className="animate-spin" />}
            {file || storedText !== 'WithoutColumns' ? 'Read split times' : 'Use the kept copy'}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
