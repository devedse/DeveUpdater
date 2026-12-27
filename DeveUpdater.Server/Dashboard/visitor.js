// Which download suits the PC that looks at the page; used by the dashboard and the player page.

// The visitor's system as a .NET runtime identifier ("win-x64", "win-arm64", "linux-x64", "linux-arm64", "win-x86", …),
// or null when it is not Windows or Linux. Browsers hide the CPU on Windows, except Chrome and Edge when asked; without
// an answer it is x64.
async function visitorSystem() {
  const ua = navigator.userAgent, platform = navigator.userAgentData?.platform ?? navigator.platform ?? '';
  const os = /Windows/i.test(ua + platform) ? 'win' : /Android|iPhone|iPad|Mac/i.test(ua) ? null : /Linux|X11/i.test(ua + platform) ? 'linux' : null;
  if (!os) return null;
  let arch = /aarch64|arm64/i.test(ua + platform) ? 'arm64' : 'x64';
  try {
    const hints = await navigator.userAgentData?.getHighEntropyValues(['architecture', 'bitness']);
    if (hints?.architecture) arch = hints.architecture === 'arm' ? (hints.bitness === '32' ? 'arm' : 'arm64') : (hints.bitness === '32' ? 'x86' : 'x64');
  } catch { }
  return `${os}-${arch}`;
}

// The download to suggest out of `rids` for `system`: { rid, emulated }, or null when none of them runs on it.
// An x64 PC only gets x64. Windows on ARM gets ARM when there is one, otherwise x64, which Windows 11 on ARM runs too
// (emulated). Linux on ARM gets only ARM: it does not run x64 programs.
function suggestDownload(rids, system) {
  if (!system) return null;
  if (rids.includes(system)) return { rid: system, emulated: false };
  if (system === 'win-arm64' && rids.includes('win-x64')) return { rid: 'win-x64', emulated: true };
  return null;
}
