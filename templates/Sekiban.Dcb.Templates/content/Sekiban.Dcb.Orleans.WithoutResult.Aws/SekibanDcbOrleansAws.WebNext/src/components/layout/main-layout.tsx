import { NavMenu } from "./nav-menu";

export function MainLayout({ children }: { children: React.ReactNode }) {
  return (
    <div className="flex min-h-screen bg-background">
      {/* Sidebar */}
      <aside className="fixed left-0 top-0 z-40 h-screen w-64 bg-sidebar">
        <div className="flex h-full flex-col">
          {/* Logo */}
          <div className="flex h-16 items-center gap-3 border-b border-white/10 px-4">
            <div className="flex h-9 w-9 items-center justify-center rounded-lg bg-sidebar-accent">
              <svg className="h-5 w-5 text-white" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M13 10V3L4 14h7v7l9-11h-7z" />
              </svg>
            </div>
            <div>
              <p className="text-sm font-semibold text-sidebar-foreground">Sekiban DCB</p>
              <p className="text-xs text-sidebar-foreground/60">Orleans Platform</p>
            </div>
          </div>

          {/* Navigation */}
          <div className="flex-1 overflow-y-auto py-4 scrollbar-thin">
            <NavMenu />
          </div>
        </div>
      </aside>

      {/* Page Content */}
      <main className="min-w-0 flex-1 p-6 pl-[17.5rem]">{children}</main>
    </div>
  );
}
