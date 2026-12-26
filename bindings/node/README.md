# GraphQLite per Node.js

Prototipo: il motore di GraphQLite dentro il processo di Node, senza server e senza .NET installato.

```js
const { Database } = require("graphqlite");
const db = new Database("mydb");                    // una directory, oppure ":memory:"

await db.run("UNWIND $rows AS r CREATE (p:Person) SET p = r", { rows: [{ name: "Ada", age: 36 }] });
for (const { p } of await db.run("MATCH (p:Person) RETURN p")) console.log(p.labels, p.properties.name);

db.runSync("MATCH (p:Person) RETURN count(p) AS n")[0].n;   // blocca il thread: la più veloce per query piccole
for await (const row of db.stream("MATCH (p:Person) RETURN p.name AS name")) console.log(row.name);

await db.transaction(async tx => {
    await tx.run("CREATE (:Person {name: $name})", { name: "Alan" });
});                                                 // commit alla fine, rollback se fallisce
await db.backup("copia");                           // a database aperto, in una directory nuova
db.close();
```

- I tipi sono in `index.d.ts`. Gli errori sono `Error` con `code` uguale al nome dell'eccezione (`CypherSyntaxException`…).
- Un numero senza decimali diventa un intero (`1.0` in JavaScript è `1`). Gli interi oltre 2^53 tornano come `bigint`.
- `datetime` diventa `Date` (al millisecondo, senza fuso orario); gli altri tipi temporali sono stringhe ISO.
- Per un import grande conviene una transazione con blocchi da circa 10 mila righe, preparando un blocco mentre si scrive
  il precedente (vedi `bench.js`).
- Con una transazione di scrittura aperta, `runSync` di un'altra scrittura dà errore invece di bloccarsi per sempre.

## Compilazione

Servono l'SDK di .NET 10 e un linker C++ (su Windows: "Sviluppo di applicazioni desktop con C++" di Visual Studio). Il
risultato vale per il sistema su cui si compila; provato solo su Windows x64.

```powershell
npm run build
```

```powershell
npm test
```
