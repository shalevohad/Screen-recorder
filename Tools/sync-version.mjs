import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const repoRoot = path.resolve(__dirname, '..');

function resolveTargetVersion() {
    const cliArg = process.argv[2]?.trim();
    if (cliArg && /^\d+\.\d+\.\d+$/.test(cliArg)) {
        return cliArg;
    }

    const versionPropPath = path.join(repoRoot, 'Version.props');
    const propXml = fs.readFileSync(versionPropPath, 'utf8');
    const match = propXml.match(/<SystemVersion[^>]*>(\d+\.\d+\.\d+)<\/SystemVersion>/);
    if (!match) {
        throw new Error(`Could not parse <SystemVersion> from ${versionPropPath}`);
    }
    return match[1];
}

function updateJsonVersion(relativePath, targetVersion, isLockfile = false) {
    const fullPath = path.join(repoRoot, relativePath);
    if (!fs.existsSync(fullPath)) {
        return false;
    }

    const original = fs.readFileSync(fullPath, 'utf8');
    const hadTrailingNewline = original.endsWith('\n');
    const data = JSON.parse(original);
    let changed = false;

    if (data.version !== targetVersion) {
        data.version = targetVersion;
        changed = true;
    }

    if (isLockfile && data.packages && data.packages[''] && data.packages[''].version !== targetVersion) {
        data.packages[''].version = targetVersion;
        changed = true;
    }

    if (!changed) {
        return false;
    }

    const serialized = JSON.stringify(data, null, 2) + (hadTrailingNewline ? '\n' : '');
    fs.writeFileSync(fullPath, serialized, 'utf8');
    console.log(`[sync-version] Updated ${relativePath} -> ${targetVersion}`);
    return true;
}

const targetVersion = resolveTargetVersion();

const targets = [
    { file: 'ITB-SCREEN-RECORDER.Server/ClientApp/package.json', lock: false },
    { file: 'ITB-SCREEN-RECORDER.Server/ClientApp/package-lock.json', lock: true },
    { file: 'Features/Extractor/ITB-SCREEN-RECORDER.Features.Extractor/Client/package.json', lock: false },
    { file: 'Features/Extractor/ITB-SCREEN-RECORDER.Features.Extractor/Client/package-lock.json', lock: true },
    { file: 'Features/Extractor/ITB-SCREEN-RECORDER.Features.Extractor/feature.json', lock: false },
    { file: 'Features/ExtractorAdvanced/ITB-SCREEN-RECORDER.Features.ExtractorAdvanced/Client/package.json', lock: false },
    { file: 'Features/ExtractorAdvanced/ITB-SCREEN-RECORDER.Features.ExtractorAdvanced/Client/package-lock.json', lock: true },
    { file: 'Features/ExtractorAdvanced/ITB-SCREEN-RECORDER.Features.ExtractorAdvanced/feature.json', lock: false }
];

let updatedCount = 0;
for (const entry of targets) {
    if (updateJsonVersion(entry.file, targetVersion, entry.lock)) {
        updatedCount++;
    }
}

console.log(`[sync-version] System version ${targetVersion} synchronized (${updatedCount} files updated).`);
