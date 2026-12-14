--!strict
-- Native Game UI radio station example (vise.gameui.radio.*).
--
-- Adds a station label/tile, changes the tile picture, then removes it. The
-- station table is the title's StationList; the label goes through the text
-- hook and the tile picture through the picture asset override. On a host
-- without the radio bridge the calls return false and a reason.

local started = false
local station_id: number? = nil
local picture_key: string? = nil

local function cleanup()
    if type(vise.gameui) ~= "table" then
        station_id = nil
        picture_key = nil
        return
    end
    if station_id ~= nil then
        local removed, remove_err = vise.gameui.radio.station_remove(station_id)
        if removed then
            vise.log("radio: station removed")
        else
            vise.log("radio: remove deferred: " .. tostring(remove_err))
        end
        station_id = nil
    end
    if picture_key ~= nil then
        pcall(vise.gameui.picture_release, picture_key)
        picture_key = nil
    end
end

vise.on_tick(function(_dt)
    if started then
        return
    end
    started = true

    if type(vise.gameui) ~= "table" then
        vise.log("vise.gameui is not available in this host")
        return
    end
    if not vise.gameui.available() then
        vise.log("game ui: " .. tostring(vise.gameui.status()))
        return
    end

    local picture, picture_err = vise.gameui.picture_load("examples/game_ui_quadrants.png",
        "vise_radio_tile")
    if type(picture) == "string" then
        picture_key = picture
    else
        vise.log("radio: no tile picture: " .. tostring(picture_err))
    end

    local id, err = vise.gameui.radio.station_add("VISE RADIO", picture_key)
    if type(id) ~= "number" then
        vise.log("radio: station refused: " .. tostring(err))
        cleanup()
        return
    end
    station_id = id
    vise.log("radio: station added, id " .. tostring(id))

    if picture_key ~= nil then
        local ok, tile_err = vise.gameui.radio.tile_set(id, picture_key)
        if not ok then
            vise.log("radio: tile refused: " .. tostring(tile_err))
        end
    end

    -- Keep it for a few seconds, then take it out again.
    vise.wait(5000)
    cleanup()
end)

vise.on_unload(function(reason: string)
    if reason ~= "shutdown" then
        cleanup()
    end
end)
