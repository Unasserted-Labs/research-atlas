# Continuing from a historical checkpoint

Every project can pin and fork expertise. Source worktrees are available when the project is a Git checkout and ATLAS has a recorded source revision.

Use a pinned view to ask about an old decision. A knowledge pin determines which records the agent can see. It does not change files. Inspect the checkpoint’s Git revision and limitations before using its findings with a different checkout.

For an independent coding session, select the checkpoint in ATLAS and use **Fork** to give the experiment its own knowledge branch. **Worktree** lists branches whose current heads match the selected checkpoint. Reusing a branch will share future knowledge commits with other bindings on that branch.

Choose one of the following options.

- **Register an existing worktree** attaches a linked checkout of the same local Git repository. Verify its code revision yourself. ATLAS leaves those files unchanged, even when their revision differs from the checkpoint.
- **Create worktree** requires a **new absolute directory** outside the source repository. Its parent must already exist and the path must be local and free of symbolic links and junctions.

Use this feature only with a trusted repository. Packaged builds include Git. ATLAS uses Git to manage expertise. Source checkout inspection reads metadata directly. Creating a worktree additionally runs Git on the source repository.

The new worktree uses a detached HEAD at the recorded commit. Your original checkout, staged changes and uncommitted files remain in place. ATLAS issues a separate read-only connection for the checkout. Review the Codex Desktop configuration and enable checkpoint writes on that connection when ready. Removing this binding preserves the Git worktree and the shared knowledge branch. A knowledge branch and a Git branch are independent. Create a Git branch in the new worktree before committing changes you want to keep.

## What can be reproduced

- The saved SHA must identify a full local commit. Branch names, abbreviated SHAs, missing objects and blob IDs cannot substitute for the original commit. Knowledge remains available if Git cannot reproduce it.
- The commit contains tracked Git data. Dirty or unknown status means the original working files may have differed. ATLAS cannot recover uncommitted changes or untracked files from the knowledge checkpoint.
- An isolated index materializes the recorded files without running repository checkout hooks or configured smudge filters. The result may contain Git LFS pointers. Submodules are not initialized. Check any repository-specific setup before building.
- If creation fails or is interrupted, inspect the destination and run `git worktree list` in the source repository before retrying. ATLAS never forces an overwrite or recursively removes a user destination to clean up a partial checkout.
