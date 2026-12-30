/** Proxy a server-sent event stream from the API. */
export async function proxyEventStream(request: Request, apiPath: string, label: string): Promise<Response> {
  console.info(`[SSE][${label}] Proxy connect.`);
  const apiRes = await fetch(`${process.env.API_BASE_URL}${apiPath}`, {
    signal: request.signal,
    cache: "no-store",
  });

  if (!apiRes.ok || !apiRes.body) {
    console.warn(`[SSE][${label}] Upstream stream unavailable.`, apiRes.status);
    return new Response("Stream unavailable", { status: apiRes.status });
  }

  return new Response(apiRes.body, {
    headers: {
      "Content-Type": "text/event-stream",
      "Cache-Control": "no-cache",
      Connection: "keep-alive",
      "X-Accel-Buffering": "no",
    },
  });
}
