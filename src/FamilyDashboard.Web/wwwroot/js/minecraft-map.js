// Flat Minecraft map for the Minecraft Map widget, built on Leaflet (vendored in lib/leaflet).
//
// It draws BlueMap's low-detail tiles rather than embedding BlueMap's own 3D page, which needs WebGL
// and far more memory than a small kitchen display has to spare.
window.minecraftMap = (() => {
    const TileSize = 500;           // pixels
    // BlueMap draws the world at three detail levels: a pixel covers 1, 5 or 25 blocks. Using the coarser
    // ones when zoomed out keeps the number of tiles small. Zoom 0 is one screen pixel per
    // block and each step out halves that. Leaflet checks these limits against both the exact and the
    // rounded zoom, so they have to fall on halves for the levels to meet without a gap.
    const Levels = [
        { lod: 1, blocks: 1, nativeZoom: 0, minZoom: -1.5, maxZoom: 4 },
        { lod: 2, blocks: 5, nativeZoom: -2, minZoom: -3.5, maxZoom: -1.5 },
        { lod: 3, blocks: 25, nativeZoom: -2, minZoom: -5, maxZoom: -3.5 }
    ];
    const MinZoom = -5;
    const MaxZoom = 4;
    const RefreshMs = 60000;        // how often visible tiles are fetched again as the world changes
    const IdleMs = 30000;           // after this long untouched, the map goes back to its usual view
    const maps = new WeakMap();

    // North (-z) is up. Leaflet's simple CRS has y growing upwards, so latitude is -z.
    const toLatLng = (x, z) => L.latLng(-z, x);

    function drawTile(canvas, image, blocks) {
        const context = canvas.getContext('2d', { willReadFrequently: true });
        context.clearRect(0, 0, TileSize, TileSize);
        // The image is 501 x 1002: colors on top, and below them each block's height in green and blue.
        // The extra last row and column aren't part of this tile, so they are left out.
        if (image.width < TileSize + 1 || image.height < 2 * (TileSize + 1)) {
            context.drawImage(image, 0, 0);
            return;
        }
        const source = new OffscreenCanvas(image.width, image.height).getContext('2d', { willReadFrequently: true });
        source.drawImage(image, 0, 0);
        const stride = image.width;
        const color = source.getImageData(0, 0, TileSize, TileSize);
        const meta = source.getImageData(0, TileSize + 1, stride, TileSize + 1).data;
        const heightAt = (x, z) => {
            const i = (z * stride + x) * 4;
            const value = (meta[i + 1] << 8) | meta[i + 2];
            return value > 32767 ? value - 65536 : value;
        };
        // Light slopes from the north-west so hills and cliffs show, as on an in-game map. Neighbouring
        // pixels are further apart on the coarser levels, so the same hill makes a bigger step there.
        const strength = 0.07 / Math.sqrt(blocks);
        for (let z = 0; z < TileSize; z++) {
            for (let x = 0; x < TileSize; x++) {
                const i = (z * TileSize + x) * 4;
                if (color.data[i + 3] === 0) {
                    continue;
                }
                const slope = heightAt(Math.min(x + 1, TileSize - 1), Math.min(z + 1, TileSize - 1)) - heightAt(x, z);
                const shade = 1 - Math.max(-0.21, Math.min(0.21, slope * strength));
                color.data[i] *= shade;
                color.data[i + 1] *= shade;
                color.data[i + 2] *= shade;
            }
        }
        context.putImageData(color, 0, 0);
    }

    function loadTile(canvas, coords, level, done) {
        const image = new Image();
        image.onload = () => {
            // The tile may have scrolled away, or the map gone, while this was loading.
            if (!canvas.discarded) {
                drawTile(canvas, image, level.blocks);
            }
            done?.(null, canvas);
        };
        // An unexplored tile has no picture; leaving it blank is right.
        image.onerror = () => done?.(null, canvas);
        image.src = `minecraft-map/tiles/${level.lod}/${coords.x}/${coords.y}?v=${Math.floor(Date.now() / RefreshMs)}`;
    }

    function createLayer(level) {
        const Layer = L.GridLayer.extend({
            createTile(coords, done) {
                const canvas = document.createElement('canvas');
                canvas.width = canvas.height = TileSize;
                canvas.className = 'minecraft-map-tile';
                loadTile(canvas, coords, level, done);
                return canvas;
            }
        });
        const layer = new Layer({
            // Laid out at a zoom where this is a whole number and not huge: browsers leave parts of
            // elements many thousands of pixels wide unpainted, even when they are scaled down.
            tileSize: TileSize * level.blocks * Math.pow(2, level.nativeZoom),
            minNativeZoom: level.nativeZoom,
            maxNativeZoom: level.nativeZoom,
            minZoom: level.minZoom,
            maxZoom: level.maxZoom,
            keepBuffer: 0
        });
        layer.on('tileunload', event => { event.tile.discarded = true; });
        return layer;
    }

    /** The zoom buttons. CSS hides them where there is no touch screen and no mouse has moved lately. */
    function addControls(state) {
        const control = L.control({ position: 'bottomright' });
        control.onAdd = () => {
            const box = L.DomUtil.create('div', 'minecraft-map-controls');
            const button = (text, label, action) => {
                const item = L.DomUtil.create('button', 'minecraft-map-button', box);
                item.type = 'button';
                item.textContent = text;
                item.title = label;
                item.setAttribute('aria-label', label);
                item.addEventListener('click', action);
                return item;
            };
            const zoomBy = step => {
                hold(state);
                state.map.setZoom(state.map.getZoom() + step);
            };
            state.resetButton = button('Reset', 'Back to the usual view', () => release(state));
            state.resetButton.classList.add('minecraft-map-reset');
            state.resetButton.hidden = true;
            state.inButton = button('+', 'Zoom in', () => zoomBy(1));
            state.outButton = button('\u2212', 'Zoom out', () => zoomBy(-1));
            L.DomEvent.disableClickPropagation(box);
            L.DomEvent.disableScrollPropagation(box);
            return box;
        };
        control.addTo(state.map);

        // The browser also sends a mousemove when the page changes under a pointer that is standing still.
        let last = null;
        state.map.getContainer().addEventListener('mousemove', event => {
            const moved = last !== null && (event.screenX !== last.x || event.screenY !== last.y);
            last = { x: event.screenX, y: event.screenY };
            if (moved) {
                state.map.getContainer().classList.add('has-mouse');
                clearTimeout(state.mouseTimer);
                state.mouseTimer = setTimeout(() => state.map.getContainer().classList.remove('has-mouse'), IdleMs);
            }
        });
    }

    /** Someone is using the map: stop following players, and ask the dashboard to stay on this screen. */
    function hold(state) {
        state.held = true;
        state.resetButton.hidden = false;
        clearTimeout(state.idleTimer);
        state.idleTimer = setTimeout(() => release(state), IdleMs);
        // The server only needs to hear about it now and then, not for every movement.
        const now = Date.now();
        if (!state.reportedAt || now - state.reportedAt > 2000) {
            state.reportedAt = now;
            state.owner?.invokeMethodAsync('OnMapUsed').catch(() => { });
        }
    }

    function release(state) {
        clearTimeout(state.idleTimer);
        state.held = false;
        state.placed = false;
        state.resetButton.hidden = true;
        fit(state);
    }

    /** Whole-pixel tiles: a fractional size leaves hairline gaps between them. */
    function snapZoom(zoom) {
        const limited = Math.max(MinZoom, Math.min(MaxZoom, zoom));
        const rounded = Math.round(limited);
        const level = Levels.find(item => rounded >= item.minZoom && rounded <= item.maxZoom);
        const span = TileSize * level.blocks;
        return Math.max(MinZoom, Math.log2(Math.max(1, Math.floor(span * Math.pow(2, limited) + 1e-6)) / span));
    }

    function setView(state, center, zoom) {
        state.moving = true;
        try {
            state.map.setView(center, zoom, { animate: false });
        } finally {
            state.moving = false;
        }
    }

    function create(element, owner) {
        if (!window.L || maps.has(element)) {
            return;
        }

        // Dragging and pinching follow the screen, so they'd go the wrong way on a display that the
        // dashboard turns with CSS. The buttons work either way.
        const turned = element.closest('.rotate-90, .rotate-180, .rotate-270') !== null;
        const map = L.map(element, {
            crs: L.CRS.Simple,
            zoomSnap: 0,
            minZoom: MinZoom,
            maxZoom: MaxZoom,
            zoomControl: false,
            attributionControl: false,
            dragging: !turned,
            touchZoom: !turned,
            scrollWheelZoom: !turned,
            inertia: false,
            doubleClickZoom: false,
            boxZoom: false,
            keyboard: false,
            fadeAnimation: false,
            zoomAnimation: false
        });
        const state = { map, owner, layers: [], markers: new Map(), players: [], blocksWide: 400 };
        addControls(state);
        map.on('movestart', () => {
            if (!state.moving) {
                hold(state);
            }
        });
        map.on('zoomend', () => {
            const zoom = map.getZoom();
            state.inButton.disabled = zoom > MaxZoom - 0.01;
            state.outButton.disabled = zoom < MinZoom + 0.01;
            const snapped = snapZoom(zoom);
            if (!state.moving && Math.abs(snapped - zoom) > 1e-6) {
                setView(state, map.getCenter(), snapped);
            }
        });
        setView(state, toLatLng(0, 0), 0);
        for (const level of Levels) {
            const layer = createLayer(level);
            layer.addTo(map);
            state.layers.push({ layer, level });
        }
        // Redraw in place: replacing the layer would flash the background.
        state.timer = setInterval(() => {
            for (const { layer, level } of state.layers) {
                for (const tile of Object.values(layer._tiles)) {
                    loadTile(tile.el, tile.coords, level);
                }
            }
        }, RefreshMs);
        // The widget is sized by the dashboard grid, so keep Leaflet's idea of the size current.
        state.observer = new ResizeObserver(() => {
            state.moving = true;
            map.invalidateSize({ animate: false });
            state.moving = false;
            fit(state);
        });
        state.observer.observe(element);
        maps.set(element, state);
    }

    /** Shows the chosen width, centred on the players or on spawn, zooming out if they are far apart. */
    function fit(state) {
        if (state.held) {
            return;
        }
        const size = state.map.getSize();
        if (size.x === 0 || size.y === 0) {
            return;
        }
        let center = toLatLng(0, 0);
        let zoom = Math.log2(size.x / state.blocksWide);
        if (state.players.length > 0) {
            const bounds = L.latLngBounds(state.players.map(player => toLatLng(player.x, player.z)));
            center = bounds.getCenter();
            const across = (bounds.getEast() - bounds.getWest()) * 1.3;
            const down = (bounds.getNorth() - bounds.getSouth()) * 1.3;
            zoom = Math.min(zoom, Math.log2(size.x / Math.max(across, 1)), Math.log2(size.y / Math.max(down, 1)));
        }
        zoom = snapZoom(zoom);
        // Following every step would keep the display repainting, so small moves only move the marker.
        const current = state.map.getCenter();
        const slack = Math.min(size.x, size.y) / Math.pow(2, zoom) * 0.2;
        const moved = Math.abs(current.lat - center.lat) > slack || Math.abs(current.lng - center.lng) > slack;
        if (moved || Math.abs(state.map.getZoom() - zoom) > 0.05 || !state.placed) {
            setView(state, center, zoom);
            state.placed = true;
        }
    }

    function update(element, players, blocksWide) {
        const state = maps.get(element);
        if (!state) {
            return;
        }
        state.players = players;
        if (blocksWide > 0 && blocksWide !== state.blocksWide) {
            state.blocksWide = blocksWide;
            state.placed = false;
        }

        const seen = new Set();
        for (const player of players) {
            seen.add(player.id);
            const position = toLatLng(player.x, player.z);
            let marker = state.markers.get(player.id);
            if (marker) {
                marker.setLatLng(position);
                continue;
            }
            const icon = L.divIcon({
                html: '<div class="minecraft-player"><span class="minecraft-player-dot"></span><span class="minecraft-player-name"></span></div>',
                className: 'minecraft-player-wrap',
                iconSize: [0, 0]
            });
            marker = L.marker(position, { icon, keyboard: false, interactive: false }).addTo(state.map);
            // Names come from the game server, so they go in as text, never markup.
            marker.getElement().querySelector('.minecraft-player-name').textContent = player.name;
            state.markers.set(player.id, marker);
        }
        for (const [id, marker] of state.markers) {
            if (!seen.has(id)) {
                marker.remove();
                state.markers.delete(id);
            }
        }
        fit(state);
    }

    function dispose(element) {
        const state = maps.get(element);
        if (!state) {
            return;
        }
        clearInterval(state.timer);
        clearTimeout(state.idleTimer);
        clearTimeout(state.mouseTimer);
        state.observer.disconnect();
        state.map.remove();
        maps.delete(element);
    }

    return { create, update, dispose };
})();
