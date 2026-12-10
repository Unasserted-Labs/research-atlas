# Workspace layout

Atlas has two main views: **Chat** for questions, research progress, and decisions, and **Map** for browsing saved knowledge. Layout changes preserve the selected topic and current conversation.

## Chat navigation and side discussions

The sidebar lists independent conversations and their side discussions, with **New chat**, **Needs review**, and **Settings**. Use its panel button to collapse or restore it on desktop. This device preference applies across workspaces; a restoring control stays visible. Narrow screens use a navigation drawer.

A message's menu offers **Discuss in a side chat**. A child discussion has a **Back to parent chat** link, and its answers can be sent back explicitly. Opening or sharing a discussion does not authorize new research. See [conversations](conversations.md).

## Map breadcrumbs and history

**Map** opens the active research tree. Its breadcrumb begins with **All research** and follows the selected topic's ancestors. Choose any ancestor to move upward. **Back** and **Forward** retrace topics visited in the map; they do not change the selected chat's knowledge scope.

Drag to pan, use the mouse wheel or pinch gesture to zoom, or press **F** to fit. The list view offers another way to browse. **Summary & evidence** shows the selected topic's maintained overview and original records. Its action menu provides import, organization, and structural editing tools.

**Discuss** opens a conversation about the selected topic. When it lies inside the current chat's scope, Atlas can make it a side discussion of that chat. Otherwise it opens an independent scoped chat. The chat's scope stays explicit; merely selecting a map node does not retarget an existing conversation.

## Chat beside the map

Use **Show chat beside map** to keep the current conversation visible while browsing. Drag the divider to give either pane more room. The saved chat width is between 320 and 960 pixels, with a narrower displayed maximum when necessary to preserve room for the map. Reducing the window size does not discard the larger saved preference.

The divider is keyboard accessible:

- **Left / Right:** enlarge or shrink chat by 20 pixels.
- **Shift + Left / Right:** change the width by 50 pixels.
- **Home / End:** use the minimum or maximum available width.
- **Enter** or **double-click:** reset to 400 pixels.

The splitter appears only while chat is docked beside the map. Smaller screens retain the chat drawer.

## Focused conversation

Choose **Focus research chat** to give the existing conversation the full workspace. **Back to workspace** or **Escape** returns to the previous layout. An open modal handles Escape first.

Focus preserves the selected scope, unsent draft, loaded history, and reading position. It changes presentation, not the research objective, model configuration, or conversation identity.

## Header and global Settings

The map header keeps breadcrumbs, the topic title, and its actions compact. **Show research details** reveals the question, category, and scope counts. Controls retain accessible labels when shown as icons. The monochrome light, dark, and system themes are under **Settings → Appearance**.

Operational controls live in Settings: **AI provider**, **Research**, **Memory & knowledge**, **Usage & limits**, and **Connections**. **Data** contains workspace imports, exports, instructions, and organization tools. Workspace instructions remain project-specific; provider choice, autonomy defaults, memory maintenance, and context policy apply across workspaces.
