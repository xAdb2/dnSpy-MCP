using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using dnlib.DotNet;
using dnSpy.AsmEditor.UndoRedo;
using dnSpy.Contracts.Documents;
using DnSpyMcp.Mcp;

namespace DnSpyMcp.Core {
	/// <summary>What a tool changed: one line per change and module, for list_edits.</summary>
	sealed class ChangeList : Dictionary<ModuleDef, List<string>> {
		public void Add(ModuleDef module, string description) {
			if (!TryGetValue(module, out var list))
				Add(module, list = new List<string>());
			list.Add(description);
		}
	}

	/// <summary>
	/// A change made through MCP as an entry of dnSpy's undo history: the user can take it back with Ctrl+Z like any other
	/// edit, and dnSpy asks before it closes with unsaved changes.
	/// </summary>
	sealed class McpEdit : IUndoCommand {
		readonly EditState owner;
		readonly Action undo, redo;
		bool applied = true;

		public string Description { get; }
		public ChangeList Changes { get; }
		public IEnumerable<object> ModifiedObjects { get; }

		public McpEdit(EditState owner, string description, ChangeList changes, IEnumerable<object> modifiedObjects, Action undo, Action redo) {
			this.owner = owner;
			this.undo = undo;
			this.redo = redo;
			Description = description;
			Changes = changes;
			ModifiedObjects = modifiedObjects;
		}

		/// <summary>dnSpy calls this when the command is added, too: by then the tool has already made the change.</summary>
		public void Execute() {
			if (applied)
				return;
			redo();
			applied = true;
			owner.OnRedone(this);
		}

		public void Undo() {
			undo();
			applied = false;
			owner.OnUndone(this);
		}
	}

	/// <summary>Keeps track of what was changed in memory, together with dnSpy's undo history.</summary>
	sealed class EditState {
		sealed class ModuleEdits {
			public readonly List<string> Unsaved = new List<string>();
			public string LastSavedTo;
		}

		readonly Services s;
		readonly IUndoCommandService undoService;
		readonly IMethodAnnotations annotations;
		/// <summary>Every module that was edited, by a tool or in dnSpy's window.</summary>
		readonly ConditionalWeakTable<ModuleDef, ModuleEdits> modules = new ConditionalWeakTable<ModuleDef, ModuleEdits>();
		// A copy of dnSpy's undo and redo lists, oldest first; null stands for a change that was made in dnSpy's window.
		readonly List<McpEdit> history = new List<McpEdit>(), undone = new List<McpEdit>();
		McpEdit adding;
		int version;

		public EditState(Services s) {
			this.s = s;
			undoService = s.GetService<IUndoCommandService>();
			annotations = s.GetService<IMethodAnnotations>();
			undoService.OnEvent += OnUndoServiceEvent;
		}

		void OnUndoServiceEvent(object sender, UndoCommandServiceEventArgs e) {
			switch (e.Type) {
			case UndoCommandServiceEventType.Add:
				history.Add(adding);
				undone.Clear();
				if (adding == null) {
					foreach (var document in undoService.GetModifiedDocuments().OfType<IDsDocument>()) {
						if (document.ModuleDef != null)
							modules.GetOrCreateValue(document.ModuleDef);
					}
				}
				break;
			case UndoCommandServiceEventType.Undo: Move(history, undone); break;
			case UndoCommandServiceEventType.Redo: Move(undone, history); break;
			case UndoCommandServiceEventType.ClearUndo: history.Clear(); break;
			case UndoCommandServiceEventType.ClearRedo: undone.Clear(); break;
			}
			Touch();
		}

		static void Move(List<McpEdit> from, List<McpEdit> to) {
			if (from.Count == 0)
				return;
			to.Add(from[from.Count - 1]);
			from.RemoveAt(from.Count - 1);
		}

		/// <summary>Changes whenever any module is edited, by a tool or in dnSpy's window; part of every cache key.</summary>
		public int Version => Volatile.Read(ref version);

		void Touch() => Interlocked.Increment(ref version);

		public bool IsBodyModified(MethodDef method) => method != null && annotations.IsBodyModified(method);

		/// <summary>Only to be called on the UI thread, as part of a change that is committed.</summary>
		public void SetBodyModified(MethodDef method, bool modified) => annotations.SetBodyModified(method, modified);

		/// <summary>Adds a change that has just been made in memory to dnSpy's undo history and refreshes its window.</summary>
		/// <param name="undo">Takes the change back; called on the UI thread.</param>
		/// <param name="redo">Makes it again; called on the UI thread.</param>
		public void Commit(string description, ChangeList changes, Action undo, Action redo) {
			foreach (var change in changes) {
				var edits = modules.GetOrCreateValue(change.Key);
				lock (edits)
					edits.Unsaved.AddRange(change.Value);
			}
			s.UI(() => {
				var nodes = changes.Keys.Select(m => (object)s.TreeView.FindNode(m)).Where(n => n != null).ToArray();
				adding = new McpEdit(this, description, changes, nodes, undo, redo);
				try {
					undoService.Add(adding);
				}
				finally {
					adding = null;
				}
				RefreshTree();
			});
			Touch();
		}

		void RefreshTree() {
			try {
				s.TreeView.TreeView.RefreshAllNodes();
			}
			catch (Exception ex) {
				s.Log("Refreshing the tree after an edit failed: " + ex.Message);
			}
		}

		const string UndonePrefix = "undone: ";

		internal void OnUndone(McpEdit edit) => Update(edit, string.Empty, UndonePrefix);

		internal void OnRedone(McpEdit edit) => Update(edit, UndonePrefix, string.Empty);

		void Update(McpEdit edit, string oldPrefix, string newPrefix) {
			foreach (var change in edit.Changes) {
				var edits = modules.GetOrCreateValue(change.Key);
				lock (edits) {
					foreach (var text in change.Value) {
						// Gone from the list if it was not saved yet, otherwise the module now differs from the saved file.
						if (!edits.Unsaved.Remove(oldPrefix + text))
							edits.Unsaved.Add(newPrefix + text);
					}
				}
			}
			RefreshTree();
		}

		/// <summary>Takes back the most recent changes made through MCP.</summary>
		/// <returns>Their descriptions, the most recent one first.</returns>
		public List<string> Undo(int count) => s.UI(() => {
			var result = new List<string>();
			for (int i = 0; i < count; i++) {
				var last = history.Count == 0 ? null : history[history.Count - 1];
				if (last == null) {
					if (result.Count > 0)
						break;
					throw new ToolException(history.Count == 0 && !undoService.CanUndo ? "There is nothing to undo."
						: "The most recent change was made in dnSpy's window, not with these tools. Only the user can undo it (Edit > Undo).");
				}
				undoService.Undo();
				result.Add(last.Description);
			}
			return result;
		});

		/// <summary>Whether the module in memory may differ from the file it was loaded from.</summary>
		public bool IsEdited(ModuleDef module) => modules.TryGetValue(module, out _);

		/// <summary>Whether it has changes that are not in any file yet, made by a tool or in dnSpy's window.</summary>
		public bool IsUnsaved(ModuleDef module) => UnsavedCount(module) > 0 || GetUndoObject(module) is IUndoObject o && undoService.IsModified(o);

		IUndoObject GetUndoObject(ModuleDef module) => s.UI(() => {
			var node = s.TreeView.FindNode(module);
			return node == null ? null : undoService.GetUndoObject(node);
		});

		public List<string> GetUnsaved(ModuleDef module) {
			if (module == null || !modules.TryGetValue(module, out var edits))
				return new List<string>();
			lock (edits)
				return edits.Unsaved.ToList();
		}

		public int UnsavedCount(ModuleDef module) {
			if (module == null || !modules.TryGetValue(module, out var edits))
				return 0;
			lock (edits)
				return edits.Unsaved.Count;
		}

		public string LastSavedTo(ModuleDef module) => module != null && modules.TryGetValue(module, out var edits) ? edits.LastSavedTo : null;

		public void MarkSaved(ModuleDef module, string path) {
			if (IsEdited(module)) {
				var edits = modules.GetOrCreateValue(module);
				lock (edits) {
					edits.Unsaved.Clear();
					edits.LastSavedTo = path;
				}
			}
			s.UI(() => {
				var undoObject = GetUndoObject(module);
				if (undoObject != null)
					undoService.MarkAsSaved(undoObject);
			});
		}

		/// <summary>To be called when documents have been closed: the undo history must not refer to them any longer.</summary>
		public void OnClosed(IEnumerable<IDsDocument> documents) => s.UI(() => {
			var closed = new HashSet<IUndoObject>(documents.SelectMany(d => new[] { d }.Concat(d.Children)).Select(d => undoService.GetUndoObject(d)).Where(o => o != null));
			if (undoService.UndoObjects.Concat(undoService.RedoObjects).Any(closed.Contains))
				undoService.Clear();
		});
	}
}
