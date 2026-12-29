# Systems Designer

Graph Calculator's event-driven modelling workspace. Choose **Systems Designer** in the top navigation; **Resource flows** opens the earlier continuous-rate editor. Systems graphs use their own **Open… / Save…** controls and the `.gcsystem` JSON format; existing `.gceconomy` files remain supported in Resource flows.

## Build a model

1. Drag from an output port to a compatible input. Amber is execution, blue is data and teal denotes resource transactions. Wheel to zoom, middle-drag to pan, Fit to frame the active graph. Right-click the canvas or use the library to create nodes.
2. Select a node or connection to edit it in the inspector. Apply changes. A **Call** points at a reusable subgraph; double-click to open it. Every graph has one Event entry. The root ends at Stop; subgraphs return to the caller.
3. State, pool, parameter and memory keys are shared across graphs. Pool references and state references let a subgraph read or transact against the same definitions without duplicating them.
4. An Operation commits assignments atomically; right-hand expressions read the same old state. Branch tests expressions; Random chooses one output using non-negative relative weights. Numeric tables write named state columns by zero-based row index.
5. Data edges supply named formula inputs. Resource edges specify quantities on the inspecting source, sink or converter. A transaction succeeds only if all inputs, outputs, capacities and minimum units allow it; a Blocked branch handles failure. Unit 1 means indivisible amounts.
6. Chart nodes define metrics as expressions. Step inspects one execution transition; Run records a full trace. Batch uses seeded independent simulations; its chart plots empirical cumulative distributions. Pin baseline to compare. Live parameter sliders run a smaller sample after a short debounce.

## Included examples

- **Weighted rewards:** gold from 0 to 10, plus a 5% chance of exactly one item selected with weights 60/20/15/5. Showcases all three wire types.
- **Ashen Pass:** a fictional eight-encounter route, merchant, persistent encounters, multi-phase boss, weapon affinities, armor, consumables, learning across encounters/families/archetypes, wallet/death-deposit recovery, permanent loss, and weighted rewards. Each model rule is expressed through editable nodes and connections. Shared state and chart definitions can be edited in the final graph.

The example is a statistical model, not an actual playable action game or a reproduction of one. Its risk and learning coefficients are illustrative, not empirical observations. The engine executes a single control token per simulated agent, with explicit Wait nodes for simulated time; it does not yet schedule simultaneous independent actors or mix continuous-rate and event graphs in one execution. Parameters adjusted in the dashboard are temporary experiment overrides; change node defaults to persist them.
