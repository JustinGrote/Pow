import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import { constants, createReadStream, createWriteStream } from "node:fs";
import { access, mkdir, mkdtemp, readdir, rename, rm, stat } from "node:fs/promises";
import { delimiter, isAbsolute, join } from "node:path";
import { Readable } from "node:stream";
import { pipeline } from "node:stream/promises";
import { promisify } from "node:util";

const releaseRepository = "PowerShell/PowerShell";
const executableName = process.platform === "win32" ? "pwsh.exe" : "pwsh";
const releaseVersion = /^([1-9]\d*)\.(0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-(?:preview|rc)\.[1-9]\d*)?$/;

export interface PowerShellRelease {
  version: string;
  archive: string;
  digest?: string;
}

interface GitHubRelease {
  tag_name: string;
  draft: boolean;
  prerelease: boolean;
  assets: { name: string; state: string; digest?: string | null }[];
}

interface ReleaseMetadata {
  StableReleaseTag?: string;
  LTSReleaseTag?: string | string[];
  PreviewReleaseTag?: string;
}

export async function listPowerShellReleases(
  platform = process.platform, arch = process.arch,
) {
  const suffix = platform === "win32" && ["x64", "arm64", "ia32"].includes(arch)
    ? `win-${arch === "ia32" ? "x86" : arch}.zip`
    : platform === "darwin" && ["x64", "arm64"].includes(arch)
      ? `osx-${arch}.tar.gz`
      : platform === "linux" && ["x64", "arm64", "arm"].includes(arch)
        ? `linux-${arch === "arm" ? "arm32" : arch}.tar.gz`
        : undefined;
  if (!suffix) throw new Error(`No PowerShell release archive is supported for ${platform}/${arch}.`);

  const releasesUrl = `https://api.github.com/repos/${releaseRepository}/releases`;
  const [metadata, { tag_name: latestTag }] = await Promise.all([
    githubResponse(`https://raw.githubusercontent.com/${releaseRepository}/refs/heads/master/tools/metadata.json`, 20_000)
      .then(async response => await response.json() as ReleaseMetadata),
    githubResponse(`${releasesUrl}/latest`, 20_000)
      .then(async response => await response.json() as Pick<GitHubRelease, "tag_name">),
  ]);
  const byTag = new Map<string, PowerShellRelease>();
  const releases: PowerShellRelease[] = [];
  for (let page = 1; ; page++) {
    const response = await githubResponse(`${releasesUrl}?per_page=100&page=${page}`, 20_000);
    const entries = await response.json() as GitHubRelease[];
    for (const entry of entries) {
      if (entry.draft || (entry.prerelease && entry.tag_name !== metadata.PreviewReleaseTag) ||
          !entry.tag_name.startsWith("v")) continue;
      const version = entry.tag_name.slice(1);
      const match = releaseVersion.exec(version);
      if (!match || +match[1] < 7 || (+match[1] === 7 && +match[2] < 4)) continue;
      const archive = `${platform === "win32" ? "PowerShell" : "powershell"}-${version}-${suffix}`;
      const asset = entry.assets.find(asset => asset.name === archive && asset.state === "uploaded");
      if (!asset) continue;
      const release = { version, archive, digest: asset.digest ?? undefined };
      byTag.set(entry.tag_name, release);
      if (!entry.prerelease && !version.includes("-")) releases.push(release);
    }
    if (entries.length < 100) break;
  }
  const ltsTags = Array.isArray(metadata.LTSReleaseTag) ? metadata.LTSReleaseTag : [metadata.LTSReleaseTag];
  const latest = byTag.get(latestTag);
  return {
    channels: [
      { label: latest ? "$(star) GitHub Latest" : "GitHub Latest", release: latest },
      { label: "Stable", release: byTag.get(metadata.StableReleaseTag ?? "") },
      { label: "LTS", release: ltsTags.map(tag => byTag.get(tag ?? "")).find(release => release !== undefined) },
      { label: "Preview", release: byTag.get(metadata.PreviewReleaseTag ?? "") },
    ],
    releases: releases.sort((a, b) => b.version.localeCompare(a.version, "en", { numeric: true })),
  };
}

export async function downloadedPowerShell(storage: string): Promise<{ version: string; executable: string }[]> {
  const versions = await directories(storage);
  const choices = await Promise.all(versions.filter(version => releaseVersion.test(version)).map(async version => {
    const executable = join(storage, version, executableName);
    return await isExecutable(executable) ? { version, executable } : undefined;
  }));
  return choices.filter(choice => choice !== undefined)
    .sort((a, b) => b.version.localeCompare(a.version, "en", { numeric: true }));
}

export async function discoverLocalPowerShell(): Promise<string[]> {
  const windows = process.platform === "win32";
  const roots = windows
    ? [process.env.ProgramW6432, process.env.ProgramFiles, process.env["ProgramFiles(x86)"]]
      .flatMap(root => root && isAbsolute(root) ? [join(root, "PowerShell")] : [])
    : ["/opt/microsoft/powershell", "/usr/local/microsoft/powershell"];
  const installed = await Promise.all([...new Set(roots)].map(async root =>
    (await directories(root)).map(directory => join(root, directory))));
  const path = (process.env.PATH ?? "").split(delimiter).filter(directory => isAbsolute(directory));
  const candidates = [...new Set([...path, ...installed.flat()].map(directory => join(directory, executableName)))];
  const results = await Promise.all(candidates.map(async path => await isExecutable(path) ? path : undefined));
  return results.filter(path => path !== undefined);
}

export async function installPowerShellRelease(storage: string, release: PowerShellRelease): Promise<string> {
  const destination = join(storage, release.version);
  const executable = join(destination, executableName);
  if (await isExecutable(executable)) return executable;

  const baseUrl = `https://github.com/${releaseRepository}/releases/download/v${release.version}`;
  let checksum = release.digest?.match(/^sha256:([a-f0-9]{64})$/i)?.[1];
  if (!checksum) {
    const manifest = await (await githubResponse(`${baseUrl}/hashes.sha256`, 20_000)).text();
    checksum = manifest.split(/\r?\n/).map(line => /^([a-f0-9]{64})\s+\*?(\S+)$/i.exec(line))
      .find(match => match?.[2] === release.archive)?.[1];
  }
  if (!checksum) throw new Error(`GitHub did not publish a SHA-256 checksum for ${release.archive}.`);

  await mkdir(storage, { recursive: true });
  const staging = await mkdtemp(join(storage, ".install-"));
  try {
    const archive = join(staging, release.archive);
    const response = await githubResponse(`${baseUrl}/${release.archive}`, 300_000);
    if (!response.body) throw new Error(`GitHub returned an empty download for ${release.archive}.`);
    await pipeline(Readable.from(response.body), createWriteStream(archive));
    const hash = createHash("sha256");
    await pipeline(createReadStream(archive), hash);
    if (hash.digest("hex") !== checksum.toLowerCase()) {
      throw new Error(`SHA-256 checksum did not match for ${release.archive}.`);
    }

    await mkdir(join(staging, "runtime"));
    const tar = process.platform === "win32"
      ? join(process.env.SystemRoot ?? "C:\\Windows", "System32", "tar.exe")
      : "/usr/bin/tar";
    await promisify(execFile)(tar, ["-xf", release.archive, "-C", "runtime"], { cwd: staging, timeout: 60_000 });
    if (!await isExecutable(join(staging, "runtime", executableName))) {
      throw new Error(`The archive did not contain an executable ${executableName}.`);
    }
    try {
      await rename(join(staging, "runtime"), destination);
    } catch (error) {
      // Another VS Code window may have installed the same version while this one downloaded it.
      if (!await isExecutable(executable)) throw error;
    }
    return executable;
  } finally {
    await rm(staging, { recursive: true, force: true });
  }
}

async function githubResponse(url: string, timeout: number): Promise<Response> {
  const response = await fetch(url, { signal: AbortSignal.timeout(timeout) });
  if (!response.ok) {
    await response.body?.cancel();
    throw new Error(`GitHub returned HTTP ${response.status} for ${new URL(url).pathname}.`);
  }
  return response;
}

async function isExecutable(path: string): Promise<boolean> {
  try {
    if (!(await stat(path)).isFile()) return false;
    await access(path, constants.X_OK);
    return true;
  } catch (error) {
    if (!unavailable(error)) throw error;
    return false;
  }
}

async function directories(path: string): Promise<string[]> {
  try {
    return (await readdir(path, { withFileTypes: true }))
      .filter(entry => entry.isDirectory() || entry.isSymbolicLink()).map(entry => entry.name);
  } catch (error) {
    if (!unavailable(error)) throw error;
    return [];
  }
}

function unavailable(error: unknown): boolean {
  return error instanceof Error && "code" in error &&
    (error.code === "ENOENT" || error.code === "ENOTDIR" || error.code === "EACCES" ||
      error.code === "EPERM" || error.code === "ELOOP");
}
