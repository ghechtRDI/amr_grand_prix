/**
 * Ask Page (signed-in users)
 * Natural-language search over race results. The answer text is AI-written; the tables under it are
 * rows straight from the database, with the filters used so a misread question is easy to spot.
 */

import { useState } from 'react';
import { Link } from 'react-router-dom';
import { AlertCircle, Loader2, Search, Sparkles, Trophy } from 'lucide-react';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { formatTime } from '@/lib/time';
import { askQuestion } from '@/services/askService';

const MAX_LENGTH = 300; // matches AskRequest in the API

const EXAMPLES = [
  'What are the fastest five Mount Marathon times for each age group?',
  'Who won Bird Ridge each year?',
  'Fastest women over 60 at Crazy Lazy',
  'How many people finished Mount Marathon last year?',
];

const linkClass = 'font-medium text-primary hover:underline';

function ResultGroup({ group }) {
  return (
    <div>
      <div className="mb-1 flex flex-wrap items-baseline justify-between gap-2">
        {group.label && <h3 className="font-semibold">{group.label}</h3>}
        <span className="text-xs text-muted-foreground">
          Showing {group.rows.length} of {group.totalResults} {group.totalResults === 1 ? 'result' : 'results'}
        </span>
      </div>
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="w-10">#</TableHead>
            <TableHead>Runner</TableHead>
            <TableHead>Time</TableHead>
            <TableHead>Race</TableHead>
            <TableHead>Age Group</TableHead>
            <TableHead className="text-right">Gender Place</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {group.rows.map((row, i) => (
            <TableRow key={`${row.raceId}-${row.runnerId}`}>
              <TableCell className="text-muted-foreground">{i + 1}</TableCell>
              <TableCell>
                <Link to={`/runners/${row.runnerId}`} className={linkClass}>{row.runnerName}</Link>
              </TableCell>
              <TableCell className="tabular-nums">
                {row.status === 'Finished' ? formatTime(row.time) : row.status}
                {row.isCourseRecord && (
                  <Trophy className="ml-1.5 inline size-3.5 text-amber-500" aria-label="Course record" />
                )}
              </TableCell>
              <TableCell>
                <Link to={`/races/${row.raceId}/results`} className={linkClass}>{row.year} {row.raceName}</Link>
              </TableCell>
              <TableCell>{row.ageCategory ?? '—'}</TableCell>
              <TableCell className="text-right">{row.placeGender ?? '—'}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  );
}

export default function Ask() {
  const [question, setQuestion] = useState('');
  const [asked, setAsked] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [result, setResult] = useState(null);

  const ask = async (text) => {
    const trimmed = text.trim();
    if (trimmed.length < 3 || loading) return;
    setQuestion(trimmed);
    setAsked(trimmed);
    setLoading(true);
    setError('');
    setResult(null);
    try {
      setResult(await askQuestion(trimmed));
    } catch (err) {
      setError(err.message);
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="min-h-svh bg-background px-4 py-8 md:py-12">
      <div className="mx-auto flex max-w-4xl flex-col gap-6">
        <div>
          <h1 className="bg-gradient-to-r from-primary to-secondary bg-clip-text text-2xl font-semibold tracking-tight text-transparent md:text-3xl">
            Ask About Results
          </h1>
          <p className="mt-1 text-muted-foreground">
            Ask about race times, winners, and runners in plain English. Each question stands on its own.
          </p>
        </div>

        <form
          className="flex flex-col gap-2 sm:flex-row"
          onSubmit={(e) => {
            e.preventDefault();
            ask(question);
          }}
        >
          <Input
            aria-label="Your question"
            placeholder="Who has the fastest time at…"
            value={question}
            maxLength={MAX_LENGTH}
            onChange={(e) => setQuestion(e.target.value)}
          />
          <Button type="submit" disabled={loading || question.trim().length < 3}>
            {loading ? <Loader2 className="size-4 animate-spin" /> : <Search className="size-4" />}
            Ask
          </Button>
        </form>

        {!asked && (
          <div className="flex flex-wrap gap-2">
            {EXAMPLES.map((example) => (
              <Button key={example} type="button" variant="outline" size="sm" className="h-auto py-1.5 text-left whitespace-normal" onClick={() => ask(example)}>
                {example}
              </Button>
            ))}
          </div>
        )}

        <div aria-live="polite" className="flex flex-col gap-6">
          {loading && <p className="text-muted-foreground">Searching the results…</p>}

          {error && (
            <Alert variant="destructive">
              <AlertCircle />
              <AlertDescription>{error}</AlertDescription>
            </Alert>
          )}

          {result && (
            <Card>
              <CardContent className="flex flex-col gap-2">
                <p className="text-sm text-muted-foreground">{asked}</p>
                <p className="leading-relaxed whitespace-pre-line">{result.answer}</p>
                <p className="flex items-center gap-1.5 text-xs text-muted-foreground">
                  <Sparkles className="size-3.5 shrink-0" aria-hidden="true" />
                  Written by AI, which can misread a question. Check the filters and results below.
                </p>
              </CardContent>
            </Card>
          )}
        </div>

        {result?.searches.map((search, i) => (
          <Card key={i}>
            <CardContent className="flex flex-col gap-6">
              <div className="flex flex-wrap gap-1.5">
                {search.filters.map((filter) => (
                  <Badge key={filter} variant="secondary">{filter}</Badge>
                ))}
              </div>
              {search.ageGroupsMayBeIncomplete && (
                <p className="text-sm text-muted-foreground">
                  Some of these results have no age, or one estimated from the runner&apos;s other races, so age
                  groups may be incomplete.
                </p>
              )}
              {search.groups.map((group) => (
                <ResultGroup key={group.label ?? 'all'} group={group} />
              ))}
            </CardContent>
          </Card>
        ))}
      </div>
    </div>
  );
}
