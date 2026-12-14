// No credentials, persistent state, analytics or offline handling.
if (window.isSecureContext && "serviceWorker" in navigator &&
    (location.pathname === "/" || location.pathname === "/index.html")) {
  navigator.serviceWorker.register("/sw.js", {scope:"/",updateViaCache:"none"}).catch(() => {
    // Installation is optional; the ordinary online portal remains available.
  });
}
