// Read-only local game-bundle extraction. Requires Node >= 22 and pathofexile-dat@16.1.1.
import { readFile, writeFile, mkdir } from 'node:fs/promises';
import { join, resolve, dirname } from 'node:path';
import { createRequire } from 'node:module';
import { pathToFileURL } from 'node:url';

const [gameArgument, outputArgument, dependencyArgument] = process.argv.slice(2);
if (!gameArgument || !outputArgument || !dependencyArgument) {
    throw new Error('Usage: node extract_campaign.mjs <PoE2 install directory> <extraction directory> <npm dependency directory>');
}
const bundlesRoot = join(resolve(gameArgument), 'Bundles2');
const output = resolve(outputArgument);
const dependencies = createRequire(join(resolve(dependencyArgument), 'package.json'));
const bundleModule = dependencies.resolve('pathofexile-dat/bundles.js');
const packageDist = dirname(bundleModule);
const { readIndexBundle, decompressedBundleSize, decompressSliceInBundle } = await import(pathToFileURL(bundleModule));
const { unpackPaths } = await import(pathToFileURL(join(packageDist, 'bundles/index-paths.js')));
const { murmur64a } = await import(pathToFileURL(join(packageDist, 'utils/murmur2.js')));
const { readDatFile } = await import(pathToFileURL(join(packageDist, 'dat/dat-file.js')));
const { readColumn } = await import(pathToFileURL(join(packageDist, 'dat/reader.js')));
const { getHeaderLength } = await import(pathToFileURL(join(packageDist, 'dat/header.js')));
const schemaUrl = 'https://github.com/poe-tool-dev/dat-schema/releases/download/latest/schema.min.json';
await mkdir(join(output, 'tables', 'English'), { recursive: true });
let schemaText;
try { schemaText = await readFile(join(output, 'schema.json'), 'utf8'); }
catch (error) {
    if (error.code !== 'ENOENT') throw error;
    const response = await fetch(schemaUrl, { signal: AbortSignal.timeout(30_000) });
    if (!response.ok) throw new Error(`Schema download failed: ${response.status}`);
    schemaText = await response.text();
    await writeFile(join(output, 'schema.json'), schemaText);
}
const schema = JSON.parse(schemaText);
if (schema.version !== 7) throw new Error(`Unsupported schema format ${schema.version}`);

function decompress(bin) {
    const bytes = new Uint8Array(decompressedBundleSize(bin));
    decompressSliceInBundle(bin, 0, bytes);
    return bytes;
}
const index = readIndexBundle(decompress(await readFile(join(bundlesRoot, '_.index.bin'))));
const utf8 = new TextDecoder();
const utf16 = new TextDecoder('utf-16le');
const bundleNames = [];
const bundleReader = new DataView(index.bundlesInfo.buffer, index.bundlesInfo.byteOffset, index.bundlesInfo.byteLength);
for (let offset = 0; offset < bundleReader.byteLength;) {
    const length = bundleReader.getInt32(offset, true);
    bundleNames.push(utf8.decode(index.bundlesInfo.subarray(offset + 4, offset + 4 + length)));
    offset += length + 8;
}
const pathRepresentations = decompress(index.pathRepsBundle);
const laterPaths = [...new Set(unpackPaths(pathRepresentations).filter(path =>
    /^metadata\/terrain\/(oriath|nightmare|gallows\/act[56]|gallows\/leagues\/conquerors\/battlefields\/act5_)/.test(path)))];
await writeFile(join(output, 'later-assets.json'), JSON.stringify(laterPaths));

const tableColumns = {
    SanctumRooms: ['Id'],
    SanctumPersistentEffects: ['Id', 'Name', 'CurseDesc'],
    Chests: ['Id', 'Name', 'InheritsFrom'],
    WorldAreas: ['Id', 'Name', 'Act', 'IsTown', 'HasWaypoint', 'AreaLevel', 'Connections', 'Topologies', 'Bosses_MonsterVarietiesKeys'],
    MapPins: ['Id', 'WorldArea', 'WorldAreasKeys', 'Name', 'FlavourText', 'Act', 'MetadataId', 'PinProperty'],
    MinimapIcons: ['Id', 'Name'],
    ExtraTerrainFeatures: ['Id', 'ArmFiles', 'TdtFiles', 'WorldAreasKey'],
    Topologies: ['Id', 'DGRFile'],
    ExtraTerrainFeatureAreaOverrides: ['WorldArea', 'ExtraTerrainFeature1', 'ExtraTerrainFeature2']
};
const tablePaths = Object.keys(tableColumns).concat('MonsterVarieties').map(name => `data/balance/${name.toLowerCase()}.datc64`);
const assets = laterPaths.filter(path => /\.(ot|arm|tmd)$/.test(path));
const wanted = new Map([...tablePaths, ...assets].map(path => [Buffer.from(murmur64a(path)).readBigUInt64LE(), path]));
const locations = new Map();
const fileReader = new DataView(index.filesInfo.buffer, index.filesInfo.byteOffset, index.filesInfo.byteLength);
for (let offset = 0; offset < fileReader.byteLength; offset += 20) {
    const path = wanted.get(fileReader.getBigUint64(offset, true));
    if (!path) continue;
    locations.set(path, {
        bundle: fileReader.getInt32(offset + 8, true),
        offset: fileReader.getInt32(offset + 12, true),
        size: fileReader.getInt32(offset + 16, true)
    });
}
console.log(`Found ${locations.size} of ${wanted.size} requested local files`);

// Process each containing bundle once per phase; no full copy of the installed game.
async function scan(paths, handle) {
    const groups = new Map();
    for (const path of paths) {
        const location = locations.get(path);
        if (!location) throw new Error(`File missing from local index: ${path}`);
        if (!groups.has(location.bundle)) groups.set(location.bundle, []);
        groups.get(location.bundle).push([path, location]);
    }
    for (const [bundle, files] of groups) {
        const bytes = decompress(await readFile(join(bundlesRoot, bundleNames[bundle] + '.bundle.bin')));
        for (const [path, file] of files) {
            if (file.offset < 0 || file.size < 0 || file.offset + file.size > bytes.length) throw new Error(`Invalid extent: ${path}`);
            await handle(path, bytes.subarray(file.offset, file.offset + file.size));
        }
    }
}

function headerFor(column, offset) {
    const integer = { u16: [2, true], u32: [4, true], i16: [2, false], i32: [4, false], enumrow: [4, false] }[column.type];
    return { name: column.name, offset, type: {
        array: column.array, interval: column.interval,
        integer: integer && { size: integer[0], unsigned: integer[1] },
        decimal: column.type === 'f32' ? { size: 4 } : undefined,
        string: column.type === 'string' ? {} : undefined,
        boolean: column.type === 'bool' ? {} : undefined,
        key: column.type === 'row' || column.type === 'foreignrow' ? { foreign: column.type === 'foreignrow' } : undefined
    }};
}
function readTable(name, bytes) {
    const dat = readDatFile('.datc64', bytes);
    const table = schema.tables.find(t => t.name === name && t.validFor & 2);
    if (!table) throw new Error(`Missing PoE2 schema for ${name}`);
    const columns = tableColumns[name];
    const rows = Array.from({ length: dat.rowCount }, (_, _index) => ({ _index }));
    let offset = 0;
    let remaining = new Set(columns);
    for (const column of table.columns) {
        const header = headerFor(column, offset);
        offset += getHeaderLength(header, dat);
        if (offset > dat.rowLength) throw new Error(`${name}: schema no longer matches game rows`);
        if (remaining.delete(column.name)) {
            const values = readColumn(header, dat);
            for (let i = 0; i < rows.length; i++) rows[i][column.name] = values[i];
        }
        if (!remaining.size) break;
    }
    if (remaining.size) throw new Error(`${name}: missing columns ${[...remaining]}`);
    return rows;
}
const tables = {};
await scan(tablePaths, async (path, bytes) => {
    const name = Object.keys(tableColumns).find(n => path.endsWith('/' + n.toLowerCase() + '.datc64'));
    if (!name) { await writeFile(join(output, 'MonsterVarieties.datc64'), bytes); return; }
    const rows = readTable(name, bytes);
    tables[name] = rows;
    console.log(`${name}: ${rows.length} rows`);
    await writeFile(join(output, 'tables', 'English', `${name}.json`), JSON.stringify(rows, null, 2));
});
const iconNames = new Map(tables.MinimapIcons.filter(row => row.Name && !row.Name.startsWith('[DNT')).map(row => [row.Id.toLowerCase(), row]));
const objects = {};
await scan(assets.filter(path => path.endsWith('.ot')), (path, bytes) => {
    const match = utf16.decode(bytes).match(/\bicon\s*=\s*"([^"\r\n]+)"/i);
    if (match && iconNames.has(match[1].toLowerCase())) objects[path.slice(0, -3)] = iconNames.get(match[1].toLowerCase());
});
const placements = [], rooms = [];
await scan(assets.filter(path => /\.(arm|tmd)$/.test(path)), (path, bytes) => {
    const text = utf16.decode(bytes);
    const found = [];
    for (const match of text.matchAll(/"(Metadata\/[^"\r\n]+)"/gi)) {
        const object = match[1].toLowerCase().replace(/\.ot$/, '');
        const icon = objects[object];
        if (!icon) continue;
        const first = text.lastIndexOf('\n', match.index) + 1;
        const last = text.indexOf('\n', match.index);
        const line = text.slice(first, last < 0 ? undefined : last);
        const xy = line.match(/^\s*(-?\d+(?:\.\d+)?)\s+(-?\d+(?:\.\d+)?)/);
        found.push({ object, icon: icon.Id, label: icon.Name, coord: xy ? [Number(xy[1]), Number(xy[2])] : null });
    }
    if (found.length) (path.endsWith('.tmd') ? placements : rooms).push({ path, objects: found });
});
await writeFile(join(output, 'poi-objects.json'), JSON.stringify(objects, null, 2));
await writeFile(join(output, 'poi-placements.json'), JSON.stringify(placements, null, 2));
await writeFile(join(output, 'poi-rooms.json'), JSON.stringify(rooms, null, 2));
console.log(`${Object.keys(objects).length} named icon objects, ${placements.length} tile placements, ${rooms.length} room placements`);
