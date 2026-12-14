--!strict
-- A text message in the game's phone: one of the game's own messages, added
-- to the end of the thread it belongs to, with your own words if you like.
--
-- Numpad. (DECIMAL) : add the message below to its thread, reading "Meet me at
--                     the pier." Open the phone's Messages app (or the thread
--                     again) to see it.
--
-- The message is one of the "Lucia" thread on Jason's phone. A message of a
-- thread the player has no messages in yet starts that thread: it shows as a
-- new conversation at the top of the Messages list.
--
-- Underneath: VISE::_ADD_TEXT_MESSAGE, offered when the game's profile has
-- hooks.text_messages (profiles/1.0.2.1.json does), and VISE::_SET_TEXT_LABEL
-- for the words. The message is delivered for good: it goes into the game's
-- saved messages too, so from the game's next save on it is in the thread
-- whenever that save is loaded, with the game's own words once the label is
-- cleared. Try it on a copy of your save.

local MESSAGE = 0xF26D2F0F -- a message's hash in the game's text message tables
local WORDS = "Meet me at the pier."

-- Whether this script gave the message its words, so it clears only its own.
local labelled = false

local function log(message: string)
    vise.log("text_message: " .. message)
end

if not vise.native.available() then
    log("natives are not available here (offline host); nothing to do")
    return
end

local function add_message()
    -- The words first, so the message never shows with the game's. For most
    -- messages the text label is the message's own hash.
    local called, shown = pcall(vise.native.call, "VISE::_SET_TEXT_LABEL", "u32,str->b", MESSAGE, WORDS)
    if called and shown then
        labelled = true
    else
        log("the message keeps the game's words")
    end

    local ok, added = pcall(vise.native.call, "VISE::_ADD_TEXT_MESSAGE", "u32->b", MESSAGE)
    if not ok then
        log("this VISE can't add text messages: " .. tostring(added))
    elseif added then
        log("added; open the thread to see it")
    else
        log("not added: refused")
    end
end

log("loaded; Numpad. = add the message")

vise.on_tick(function(_dt: number)
    if vise.input.just_pressed("DECIMAL") then
        add_message()
    end
end)

-- The label's words outlive the script unless cleared. Natives can be called
-- when the script is reloaded or removed, not when VISE shuts down. Another
-- script that gives the same label its words is cleared too: the label has
-- one set of words, whoever set them.
vise.on_unload(function(reason: string)
    if reason ~= "shutdown" and labelled then
        pcall(vise.native.call, "VISE::_CLEAR_TEXT_LABEL", "u32->b", MESSAGE)
    end
end)
