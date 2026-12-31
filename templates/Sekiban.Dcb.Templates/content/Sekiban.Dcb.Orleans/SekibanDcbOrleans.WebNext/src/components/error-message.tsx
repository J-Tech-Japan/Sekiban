import { Button } from "@/components/ui/button";

/** Shows the error of a request, and nothing when there is none. */
export function ErrorMessage({ message, onRetry }: { message?: string; onRetry?: () => void }) {
  if (!message) return null;
  return (
    <div role="alert" className="whitespace-pre-line rounded-md bg-destructive/10 p-3 text-sm text-destructive">
      {message}
      {onRetry && (
        <Button type="button" variant="outline" size="sm" className="ml-3" onClick={onRetry}>
          Try again
        </Button>
      )}
    </div>
  );
}
