/**
 * AskDrawer (signed-in users)
 * Natural-language search over race results and Grand Prix standings, in a drawer on the right that
 * opens from any page and can fill the screen. The page behind stays usable while it's a drawer, and
 * the conversation survives navigation and closing (until logout or a reload). Each question is
 * answered on its own: earlier ones aren't sent.
 */

import { useEffect, useRef, useState } from 'react';
import { Dialog as DialogPrimitive } from '@base-ui/react/dialog';
import { AlertCircle, Loader2, Maximize2, Minimize2, SendHorizontal, Sparkles, X } from 'lucide-react';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { useAuth } from '@/hooks/useAuth';
import { cn } from '@/lib/utils';
import { askQuestion } from '@/services/askService';
import AskAnswer from './AskAnswer';

const MAX_LENGTH = 300; // matches AskRequest in the API

const EXAMPLES = [
  'What are the fastest five Mount Marathon times for each age group?',
  'Who won Bird Ridge each year?',
  'Fastest women over 60 at Crazy Lazy',
  'Who won the Grand Prix each year?',
  'How many people finished Mount Marathon last year?',
];

// For accounts linked to a runner, who can ask about themselves
const MY_EXAMPLES = ['What is my best time on each course?', 'How did I do in the Grand Prix each year?'];

function Conversation({ entries }) {
  const lastRef = useRef(null);

  // Show the newest question from its top: on asking, and on reopening the drawer
  useEffect(() => {
    lastRef.current?.scrollIntoView({ block: 'start' });
  }, [entries.length]);

  return entries.map(({ id, question, result, error }, i) => (
    <div key={id} ref={i === entries.length - 1 ? lastRef : undefined} className="flex scroll-mt-4 flex-col gap-4">
      <p className="max-w-[85%] self-end rounded-xl bg-muted px-3 py-2 break-words">{question}</p>
      {error && (
        <Alert variant="destructive">
          <AlertCircle />
          <AlertDescription>{error}</AlertDescription>
        </Alert>
      )}
      {result && <AskAnswer result={result} />}
      {!error && !result && (
        <p className="flex items-center gap-2 text-muted-foreground">
          <Loader2 className="size-4 animate-spin" aria-hidden="true" />
          Searching the results…
        </p>
      )}
    </div>
  ));
}

export default function AskDrawer() {
  const { user } = useAuth();
  const [open, setOpen] = useState(false);
  const [fullScreen, setFullScreen] = useState(false);
  const [question, setQuestion] = useState('');
  const [entries, setEntries] = useState([]); // { id, question, result?, error? }
  const [loading, setLoading] = useState(false);
  const inputRef = useRef(null);

  const ask = async (text) => {
    const trimmed = text.trim();
    if (trimmed.length < 3 || loading) return;
    const id = entries.length;
    const update = (changes) => setEntries((prev) => prev.map((e) => (e.id === id ? { ...e, ...changes } : e)));
    setEntries((prev) => [...prev, { id, question: trimmed }]);
    setQuestion('');
    setLoading(true);
    try {
      update({ result: await askQuestion(trimmed) });
    } catch (err) {
      update({ error: err.message });
    } finally {
      setLoading(false);
    }
  };

  // Following a link in an answer: get out of the way of the page it opens
  const handleContentClick = (e) => {
    if (!e.target.closest('a') || e.metaKey || e.ctrlKey || e.shiftKey) return;
    setFullScreen(false);
    if (window.matchMedia('(max-width: 639px)').matches) setOpen(false); // the drawer covers small screens
  };

  const FullScreenIcon = fullScreen ? Minimize2 : Maximize2;
  const fullScreenLabel = fullScreen ? 'Exit full screen' : 'Full screen';
  const columnClass = cn('mx-auto w-full', fullScreen && 'max-w-4xl');

  return (
    <DialogPrimitive.Root open={open} onOpenChange={setOpen} modal={fullScreen} disablePointerDismissal>
      {!open && (
        <Button
          type="button"
          aria-label="Ask about results"
          aria-haspopup="dialog"
          onClick={() => setOpen(true)}
          className="fixed right-4 bottom-4 z-40 h-11 gap-2 rounded-full px-4 shadow-lg print:hidden"
        >
          <Sparkles className="size-4" aria-hidden="true" />
          Ask
        </Button>
      )}

      <DialogPrimitive.Portal>
        <DialogPrimitive.Popup
          initialFocus={inputRef}
          className={cn(
            'fixed inset-y-0 right-0 z-50 flex w-full flex-col bg-background text-foreground shadow-2xl duration-200 outline-none data-open:animate-in data-open:slide-in-from-right data-closed:animate-out data-closed:slide-out-to-right print:hidden',
            !fullScreen && 'border-l border-border sm:w-[30rem]'
          )}
        >
          <div className="flex items-center gap-1 border-b border-border px-4 py-2">
            <DialogPrimitive.Title className="mr-auto flex items-center gap-2 font-semibold">
              <Sparkles className="size-4 text-primary" aria-hidden="true" />
              Ask About Results
            </DialogPrimitive.Title>
            <Button
              type="button"
              variant="ghost"
              size="icon"
              className="hidden sm:inline-flex"
              aria-label={fullScreenLabel}
              title={fullScreenLabel}
              onClick={() => setFullScreen((v) => !v)}
            >
              <FullScreenIcon className="size-4" />
            </Button>
            <DialogPrimitive.Close render={<Button variant="ghost" size="icon" aria-label="Close" title="Close" />}>
              <X className="size-4" />
            </DialogPrimitive.Close>
          </div>

          <div className="min-h-0 flex-1 overflow-y-auto overscroll-contain p-4" onClick={handleContentClick}>
            <div className={cn(columnClass, 'flex flex-col gap-8')} role="log" aria-label="Questions and answers">
              {entries.length === 0 && (
                <div className="flex flex-col gap-4">
                  <DialogPrimitive.Description className="text-muted-foreground">
                    Ask about race times, winners, runners, and Grand Prix standings in plain English.
                  </DialogPrimitive.Description>
                  <div className="flex flex-wrap gap-2">
                    {[...(user?.runnerId ? MY_EXAMPLES : []), ...EXAMPLES].map((example) => (
                      <Button key={example} type="button" variant="outline" size="sm" className="h-auto py-1.5 text-left whitespace-normal" onClick={() => ask(example)}>
                        {example}
                      </Button>
                    ))}
                  </div>
                </div>
              )}
              <Conversation entries={entries} />
            </div>
          </div>

          <form
            className="border-t border-border p-4"
            onSubmit={(e) => {
              e.preventDefault();
              ask(question);
            }}
          >
            <div className={cn(columnClass, 'flex flex-col gap-2')}>
              <div className="flex gap-2">
                <Input
                  ref={inputRef}
                  aria-label="Your question"
                  placeholder="Who has the fastest time at…"
                  value={question}
                  maxLength={MAX_LENGTH}
                  onChange={(e) => setQuestion(e.target.value)}
                />
                <Button type="submit" size="icon" aria-label="Ask" disabled={loading || question.trim().length < 3}>
                  <SendHorizontal className="size-4" />
                </Button>
              </div>
              <p className="text-xs text-muted-foreground">Each question stands on its own, so include names and races every time.</p>
            </div>
          </form>
        </DialogPrimitive.Popup>
      </DialogPrimitive.Portal>
    </DialogPrimitive.Root>
  );
}
