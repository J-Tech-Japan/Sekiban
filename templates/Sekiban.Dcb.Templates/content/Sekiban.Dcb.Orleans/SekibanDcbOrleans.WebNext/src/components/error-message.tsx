/** Shows the error of a request, and nothing when there is none. */
export function ErrorMessage({ message }: { message?: string }) {
  if (!message) return null;
  return (
    <div role="alert" className="whitespace-pre-line rounded-md bg-destructive/10 p-3 text-sm text-destructive">
      {message}
    </div>
  );
}
