--!strict
-- UI kit example 3: a help page in the look of the game's Help: topics on the
-- left, the picked topic's text on the right, with the game's button pictures
-- in the words ({A}, {B}, {LB}, {dpad} ... each a word of its own) and **bold** parts.
-- F3 (or LB + D-pad down) opens it.

local UI = require("ui_kit")

local function topic(label: string, body: string, opts: { [string]: any }?)
    local o = opts or {}
    return UI.action(label, nil, { icon = o.icon, detail = { icon = o.icon, body = body, box = o.box } })
end

local page = UI.page({
    title = "Help",
    tabs = {
        { name = "Basics", rows = {
            UI.header("Getting Started"),
            topic("Opening the Menu", "Press {LB} and {dpad} down together, or F3 on the keyboard."),
            topic("Moving Around", "Use {dpad} to pick a topic and {A} to open it.\n\nPress {B} to go back.", { icon = "star" }),
            UI.header("Your Mod"),
            topic("What It Does", "**Example Mod** adds a help page that looks like the game's own."),
            topic("Getting Help", "Questions and fixes are on the mod's page.", { box = UI.info_box({
                image = "vi_logo", text = "Visit the mod's page for help:", link = "example.com/example-mod" }) }),
        } },
        { name = "Controls", rows = {
            UI.header("Pad"),
            topic("Change Tab", "Press {LB} or {RB} to change tab."),
            topic("Pick", "Press {A} to pick a row."),
            UI.header("Keyboard"),
            topic("Keys", "Enter picks, Backspace goes back, Q and E change tab."),
        } },
    },
})

UI.register("Help Page", page, { desc = "Topics, with the game's buttons in the text." })
UI.open_with(page, { key = "F3", pad = { "LB", "DPAD_DOWN" } })
vise.on_tick(UI.tick)
