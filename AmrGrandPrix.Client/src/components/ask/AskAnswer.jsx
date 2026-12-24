/**
 * AskAnswer
 * One answer from Ask: the AI-written text, then the tables behind it. The tables are rows straight
 * from the database, with the filters used so a misread question is easy to spot.
 */

import { Link } from 'react-router-dom';
import { Sparkles, Trophy } from 'lucide-react';
import { Badge } from '@/components/ui/badge';
import { Card, CardContent } from '@/components/ui/card';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { formatTime } from '@/lib/time';

const linkClass = 'font-medium text-primary hover:underline';

function GroupHeading({ label, shown, total, noun }) {
  return (
    <div className="mb-1 flex flex-wrap items-baseline justify-between gap-2">
      {label && <h3 className="font-semibold">{label}</h3>}
      <span className="text-xs text-muted-foreground">
        Showing {shown} of {total} {total === 1 ? noun : `${noun}s`}
      </span>
    </div>
  );
}

function Filters({ filters }) {
  return (
    <div className="flex flex-wrap gap-1.5">
      {filters.map((filter) => (
        <Badge key={filter} variant="secondary">{filter}</Badge>
      ))}
    </div>
  );
}

function RacePoints({ races }) {
  return races.map((race, i) => (
    <span key={race.raceId} className={race.counted ? undefined : 'text-muted-foreground'}>
      {i > 0 && ', '}
      <Link to={`/races/${race.raceId}/results`} className={race.counted ? linkClass : 'hover:underline'}>{race.raceName}</Link>{' '}
      <span className="tabular-nums">{race.points}</span>
      {race.isRecordBonus && (
        <Trophy className="ml-1 inline size-3.5 text-amber-500" aria-label="Includes course record bonus" />
      )}
      {!race.counted && ' (not counted)'}
    </span>
  ));
}

function StandingsGroup({ group }) {
  return (
    <div>
      <GroupHeading label={group.label} shown={group.rows.length} total={group.totalStandings} noun="standing" />
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="w-10">Rank</TableHead>
            <TableHead>Runner</TableHead>
            <TableHead>Year</TableHead>
            <TableHead>Division</TableHead>
            <TableHead className="text-right">Points</TableHead>
            <TableHead>Points by Race</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {group.rows.map((row) => (
            <TableRow key={`${row.runnerId}-${row.year}-${row.ageCategory}`}>
              <TableCell className="tabular-nums">{row.rank}</TableCell>
              <TableCell>
                <Link to={`/runners/${row.runnerId}`} className={linkClass}>{row.runnerName}</Link>
              </TableCell>
              <TableCell>
                <Link to={`/standings/${row.year}`} className={linkClass}>{row.year}</Link>
              </TableCell>
              <TableCell>{row.ageCategory ?? 'Overall'} {row.gender}</TableCell>
              <TableCell className="text-right font-medium tabular-nums">{row.totalPoints}</TableCell>
              <TableCell className="min-w-64 whitespace-normal"><RacePoints races={row.races} /></TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  );
}

function ResultGroup({ group }) {
  return (
    <div>
      <GroupHeading label={group.label} shown={group.rows.length} total={group.totalResults} noun="result" />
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

export default function AskAnswer({ result }) {
  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-col gap-2">
        <p className="leading-relaxed whitespace-pre-line">{result.answer}</p>
        <p className="flex items-center gap-1.5 text-xs text-muted-foreground">
          <Sparkles className="size-3.5 shrink-0" aria-hidden="true" />
          Written by AI, which can misread a question. Check any filters and results shown below.
        </p>
      </div>

      {result.searches.map((search, i) => (
        <Card key={i}>
          <CardContent className="flex flex-col gap-6">
            <Filters filters={search.filters} />
            {search.headToHead && <p className="font-medium">{search.headToHead}</p>}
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

      {result.standings.map((search, i) => (
        <Card key={i}>
          <CardContent className="flex flex-col gap-6">
            <Filters filters={search.filters} />
            {search.tentativeYears.length > 0 && (
              <p className="text-sm text-muted-foreground">
                Standings for {search.tentativeYears.join(', ')} aren&apos;t final and could still change.
              </p>
            )}
            {search.groups.map((group) => (
              <StandingsGroup key={group.label ?? 'all'} group={group} />
            ))}
          </CardContent>
        </Card>
      ))}
    </div>
  );
}
