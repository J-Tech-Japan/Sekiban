"use client";

import { Button } from "@/components/ui/button";

export type QuerySource = "materialized-view" | "memory";

const sources: { value: QuerySource; label: string }[] = [
  { value: "materialized-view", label: "Materialized view" },
  { value: "memory", label: "Memory projection" },
];

/** Chooses where the lists are read from. Both show the same data. */
export function QuerySourceSwitch({
  value,
  onChange,
}: {
  value: QuerySource;
  onChange: (source: QuerySource) => void;
}) {
  return (
    <div className="flex flex-wrap items-center gap-2" role="group" aria-label="Query source">
      <span className="text-sm font-medium">Query source:</span>
      {sources.map((source) => (
        <Button
          key={source.value}
          type="button"
          size="sm"
          variant={value === source.value ? "default" : "outline"}
          aria-pressed={value === source.value}
          onClick={() => onChange(source.value)}
        >
          {source.label}
        </Button>
      ))}
    </div>
  );
}
