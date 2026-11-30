Official xterm.js 6.0.0, Fit 0.11.0 and Search 0.16.0 browser distributions.
Each package ships under MIT. See its corresponding LICENSE file.

The upstream npm registry tarball integrity and copied paths are locked in
upstream.json. Browser modules keep the upstream bytes and use .js for WebView
MIME handling. The desktop app loads them from its static assets.

From the repository root use:
  node Tools/Update-XtermVendor.mjs --check
To restore the pinned assets, run the same command without --check.
