// Flat Minecraft map for the Minecraft Map widget, built on Leaflet (vendored in lib/leaflet).
//
// It draws BlueMap's low-detail tiles rather than embedding BlueMap's own 3D page, which needs WebGL
// and far more memory than a small kitchen display has to spare.
window.minecraftMap = (() => {
    const TileSize = 500;           // blocks, and pixels: this layer is one pixel per block
    const RefreshMs = 60000;        // how often visible tiles are fetched again as the world changes
    const maps = new WeakMap();

    // North (-z) is up. Leaflet's simple CRS has y growing upwards, so latitude is -z.
    const toLatLng = (x, z) => L.latLng(-z, x);

    function drawTile(canvas, image) {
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
        // Light slopes from the north-west so hills and cliffs show, as on an in-game map.
        for (let z = 0; z < TileSize; z++) {
            for (let x = 0; x < TileSize; x++) {
                const i = (z * TileSize + x) * 4;
                if (color.data[i + 3] === 0) {
                    continue;
                }
                const slope = heightAt(Math.min(x + 1, TileSize - 1), Math.min(z + 1, TileSize - 1)) - heightAt(x, z);
                const shade = 1 - Math.max(-3, Math.min(3, slope)) * 0.07;
                color.data[i] *= shade;
                color.data[i + 1] *= shade;
                color.data[i + 2] *= shade;
            }
        }
        context.putImageData(color, 0, 0);
    }

    function loadTile(canvas, coords, done) {
        const image = new Image();
        image.onload = () => {
            // The tile may have scrolled away, or the map gone, while this was loading.
            if (!canvas.discarded) {
                drawTile(canvas, image);
            }
            done?.(null, canvas);
        };
        // An unexplored tile has no picture; leaving it blank is right.
        image.onerror = () => done?.(null, canvas);
        image.src = `minecraft-map/tiles/${coords.x}/${coords.y}?v=${Math.floor(Date.now() / RefreshMs)}`;
    }

    function create(element) {
        if (!window.L || maps.has(element)) {
            return;
        }

        const map = L.map(element, {
            crs: L.CRS.Simple,
            zoomSnap: 0,
            minZoom: -4,
            maxZoom: 4,
            zoomControl: false,
            attributionControl: false,
            dragging: false,
            touchZoom: false,
            scrollWheelZoom: false,
            doubleClickZoom: false,
            boxZoom: false,
            keyboard: false,
            fadeAnimation: false,
            zoomAnimation: false
        });
        const Layer = L.GridLayer.extend({
            createTile(coords, done) {
                const canvas = document.createElement('canvas');
                canvas.width = canvas.height = TileSize;
                canvas.className = 'minecraft-map-tile';
                loadTile(canvas, coords, done);
                return canvas;
            }
        });
        map.setView(toLatLng(0, 0), 0);
        const layer = new Layer({ tileSize: TileSize, minNativeZoom: 0, maxNativeZoom: 0, minZoom: -4, maxZoom: 4, keepBuffer: 0 });
        layer.on('tileunload', event => { event.tile.discarded = true; });
        layer.addTo(map);

        const state = { map, layer, markers: new Map(), players: [], blocksWide: 400 };
        // Redraw in place: replacing the layer would flash the background.
        state.timer = setInterval(() => {
            for (const tile of Object.values(layer._tiles)) {
                loadTile(tile.el, tile.coords);
            }
        }, RefreshMs);
        // The widget is sized by the dashboard grid, so keep Leaflet's idea of the size current.
        state.observer = new ResizeObserver(() => {
            map.invalidateSize({ animate: false });
            fit(state);
        });
        state.observer.observe(element);
        maps.set(element, state);
    }

    /** Shows the chosen width, centred on the players or on spawn, zooming out if they are far apart. */
    function fit(state) {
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
        // Whole-pixel tiles: a fractional size leaves hairline gaps between them.
        zoom = Math.log2(Math.max(1, Math.floor(TileSize * Math.pow(2, zoom))) / TileSize);
        zoom = Math.max(-4, Math.min(4, zoom));
        // Following every step would keep the display repainting, so small moves only move the marker.
        const current = state.map.getCenter();
        const slack = Math.min(size.x, size.y) / Math.pow(2, zoom) * 0.2;
        const moved = Math.abs(current.lat - center.lat) > slack || Math.abs(current.lng - center.lng) > slack;
        if (moved || Math.abs(state.map.getZoom() - zoom) > 0.05 || !state.placed) {
            state.map.setView(center, zoom, { animate: false });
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
        state.observer.disconnect();
        state.map.remove();
        maps.delete(element);
    }

    return { create, update, dispose };
})();
