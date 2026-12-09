# Prompt: export research for Atlas

Paste this into the ChatGPT conversation that contains your research. Attach other notes if you want them included. It asks for a useful handoff, but Atlas does not require this template or a special Markdown schema.

```text
Create a downloadable Markdown research handoff from the research available in this conversation and the files I have provided. Preserve enough detail that another research assistant can continue without starting over.

Organize it into topics and subtopics where useful. Include:
- What I am trying to build or understand, and my constraints and preferences.
- Findings and their supporting source URLs, using only references actually available here.
- Hypotheses, assumptions, unresolved disagreements, and uncertain claims, clearly labelled.
- Decisions I explicitly made, approaches I rejected or abandoned, and why. Keep tentative suggestions distinct from my decisions.
- Experiments or implementations tried, what happened, and remaining failures.
- Important equations, code fragments, parameters, terminology, and links.
- Open questions, promising follow-up investigations, and why each matters.
- A final “Where we left off” section describing the current direction, immediate blockers, and the next useful steps.

Retain conflicting or superseded ideas with their status instead of silently replacing them. Use dates only where known; do not infer that a later paragraph is necessarily a newer decision. Identify gaps in the available history. Do not invent citations, results, quotations, decisions, or missing context. Keep meaningful technical detail rather than compressing everything into a short summary.

Save it as a readable .md file. No special metadata or JSON is required.
```

A conversation can only export the material available to it. If the research is spread over several chats, export those separately and import each file into the relevant Atlas scope. The importer can propose associations with existing topics; review those before applying each draft.
