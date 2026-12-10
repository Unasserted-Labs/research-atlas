# Workspace layout

The research workspace keeps its selected topic and conversation while you adjust the interface.

## Topic navigation

Use the panel button beside the breadcrumbs to collapse or restore topic navigation on desktop. The preference is saved on this device and applies across workspaces. The restoring control remains visible when navigation is collapsed. On narrow screens, the existing navigation drawer works independently of the desktop preference.

## Chat width

Drag the divider between research and chat to make room for reading or writing. The selected width is saved on this device. The pane stays between 320 and 960 pixels, with a narrower maximum when needed to retain at least 380 pixels for the research panel. Reducing the window size clamps the displayed width without discarding the larger saved preference.

The divider is keyboard accessible:

- **Left / Right:** enlarge or shrink chat by 20 pixels.
- **Shift + Left / Right:** change the width by 50 pixels.
- **Home / End:** use the minimum or maximum available width.
- **Enter** or **double-click:** reset to 400 pixels.

The splitter appears only when chat is docked beside the research panel. Smaller screens retain the chat drawer.

## Focused conversation

Choose **Focus research chat** in the chat header to use the full workspace for the selected conversation. **Back to workspace** or **Escape** returns to the previous layout. An open modal handles Escape first.

Focus changes the layout of the existing chat rather than opening another conversation. The selected scope, unsent draft, loaded history, and reading position remain available. The conversation uses a centered reading column in focus mode. Model settings and research scope are unchanged.

## Compact research header

Breadcrumbs, the topic title, and the main actions remain visible. Use **Show research details** to expand the question, category, depth, and scope counts. In a narrow research panel, action icons keep accessible labels and tooltips. Breadcrumbs, actions, and expanded scope details use at least 14-pixel text. Conversation text remains at least 15 pixels, increasing to 16 pixels in the desktop focused view.

## Verification

The browser suite adds coverage for the persisted navigation toggle, drag and keyboard resizing, viewport limits, compact details, focus-mode draft/history/DOM continuity, scroll restoration, and mobile exit behavior. The existing research, import, workspace organization, and backup workflows remain in the same suite.
