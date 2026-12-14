--!strict
-- Native Game UI picture example (vise.gameui.picture_load).
--
-- Loads the 2x2 test picture shipped in scripts/examples/ (top row red/green,
-- bottom row blue/white; format R,G,B,A, rows top-down), posts a card with it,
-- then releases it. On a host where pictures are not available (offline, or a
-- build whose TxdStore checks fail) the call returns false and a reason; the
-- card is posted without a picture instead.

local ICON = "examples/game_ui_quadrants.png" -- 2x2, red / green / blue / white
local EXPECTED = "2x2"

local started = false
local active_key: string? = nil
local active_notice: number? = nil

local function cleanup()
    if type(vise.gameui) ~= "table" then
        active_notice = nil
        active_key = nil
        return
    end
    if active_notice ~= nil then
        pcall(vise.gameui.cancel, active_notice)
        active_notice = nil
    end
    if active_key ~= nil then
        local ok, release_err = pcall(vise.gameui.picture_release, active_key)
        if not ok and release_err ~= nil then
            vise.log("game ui: picture release error: " .. tostring(release_err))
        end
        active_key = nil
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

    local key, why = vise.gameui.picture_load(ICON, "vise_test_quadrants")
    if type(key) == "string" then
        active_key = key
        vise.log("game ui: quadrants key " .. key .. " (expected " .. EXPECTED .. ")")
        local id, err = vise.gameui.notice("card", "VISE quadrants",
            "red green / blue white", key, 8)
        if type(id) ~= "number" then
            vise.log("game ui: card refused: " .. tostring(err))
            cleanup()
        else
            active_notice = id
            vise.log("game ui: card posted, id " .. tostring(id))
            -- Keep it on screen for a few seconds, then give the key back.
            vise.wait(5000)
            active_notice = nil
            if active_key ~= nil then
                local ok, release_err = vise.gameui.picture_release(active_key)
                if not ok and release_err ~= nil then
                    vise.log("game ui: picture release deferred: " .. tostring(release_err))
                end
                active_key = nil
            end
        end
        return
    end

    vise.log("game ui: picture not loaded: " .. tostring(why))
    local id, err = vise.gameui.notice("card", "VISE quadrants", "No picture in this host",
        nil, 8)
    if type(id) ~= "number" then
        vise.log("game ui: card refused: " .. tostring(err))
    end
end)

vise.on_unload(function(reason: string)
    if reason ~= "shutdown" then
        cleanup()
    end
end)
