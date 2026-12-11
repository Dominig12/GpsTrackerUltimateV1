using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GpsTrackerUltimateV1;

// Index the static map dictionary and tile keys, not a second DM object tree.
// DMM/TGM grid rows are stored north-to-south (matching SpacemanDMM).
public sealed record TileAtom(string TypePath,string Overrides)
{
    public string Category=>TypePath.Split('/').ElementAtOrDefault(1)??"";
    public string Label
    {
        get
        {
            var match=Regex.Match(Overrides,@"(?:^|;)\s*name\s*=\s*""((?:\\.|[^""\\])*)""");
            return match.Success?match.Groups[1].Value:TypePath.Split('/').Last().Replace('_',' ');
        }
    }
}
public sealed class DmmTileIndex
{
    private readonly Dictionary<string,TileAtom[]> definitions;
    private readonly string?[] grid;
    public int Width {get;}
    public int Height {get;}
    private DmmTileIndex(Dictionary<string,TileAtom[]> defs,string?[] grid,int width,int height)
    {definitions=defs;this.grid=grid;Width=width;Height=height;}
    public IReadOnlyList<TileAtom> At(int x,int y)
    {
        if(x<1||x>Width||y<1||y>Height)return [];
        var key=grid[(Height-y)*Width+x-1];
        return key is not null&&definitions.TryGetValue(key,out var atoms)?atoms:[];
    }
    public static DmmTileIndex Load(string path,int layer,CancellationToken ct=default)
    {
        using var reader=new StreamReader(path,Encoding.UTF8,true);
        return Parse(reader.ReadToEnd(),layer,ct);
    }
    public static DmmTileIndex Parse(string source,int layer,CancellationToken ct=default) =>
        Parse(source, layer, ct, null);

    private static DmmTileIndex Parse(string source,int layer,CancellationToken ct,Dictionary<string,string>? rawDefinitions)
    {
        if(layer<1)throw new ArgumentOutOfRangeException(nameof(layer));
        var cursor=new Cursor(source);
        var defs=new Dictionary<string,TileAtom[]>(StringComparer.Ordinal);
        int keyLength=0,width=0,height=0;
        var blocks=new List<(int X,int Y,string[] Rows)>();
        bool found=false;
        while(cursor.Skip())
        {
            ct.ThrowIfCancellationRequested();
            if(cursor.Peek=='"')
            {
                var key=cursor.Quoted('"');
                if(keyLength==0)keyLength=key.Length;
                if(keyLength==0||key.Length!=keyLength)throw new InvalidDataException("Inconsistent DMM dictionary key length.");
                cursor.Expect('=');var body=cursor.Group('(',')');
                rawDefinitions?.Add(key, body);
                var atoms=SplitAtoms(body).Select(atom=>{
                    int brace=atom.IndexOf('{');
                    return brace<0?new TileAtom(atom.Trim(),""):new TileAtom(atom[..brace].Trim(),atom[(brace+1)..].Trim().TrimEnd('}').Trim());
                }).Where(x=>x.TypePath.StartsWith('/')).ToArray();
                defs.Add(key,atoms);
            }
            else if(cursor.Peek=='(')
            {
                var coords=cursor.Group('(',')').Split(',').Select(x=>int.Parse(x.Trim(),System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                if(coords.Length!=3||coords.Any(x=>x<1)||keyLength==0)throw new InvalidDataException("Invalid DMM block coordinates.");
                cursor.Expect('=');cursor.Expect('{');var raw=cursor.Quoted('"');cursor.Expect('}');
                var rows=raw.Replace("\r","").Split('\n').Where(x=>x.Length>0).ToArray();
                foreach(var row in rows)if(row.Length%keyLength!=0)throw new InvalidDataException("Invalid DMM row length.");
                if(rows.Length==0)continue;
                width=Math.Max(width,checked(coords[0]-1+rows.Max(x=>x.Length/keyLength)));
                height=Math.Max(height,checked(coords[1]-1+rows.Length));
                if(coords[2]==layer){found=true;blocks.Add((coords[0],coords[1],rows));}
            }
            else throw new InvalidDataException("Unexpected token in DMM at "+cursor.Position);
        }
        if(!found||width<1||height<1||(long)width*height>10_000_000)throw new InvalidDataException("Missing or oversized DMM layer.");
        var grid=new string?[width*height];
        // Reuse dictionary key instances instead of allocating one string per retained tile.
        var keys=defs.Keys.ToDictionary(k=>k,k=>k,StringComparer.Ordinal);
        foreach(var block in blocks)
        {
            ct.ThrowIfCancellationRequested();
            for(int y=0;y<block.Rows.Length;y++)
                for(int x=0;x<block.Rows[y].Length/keyLength;x++)
                {
                    var key=block.Rows[y].Substring(x*keyLength,keyLength);
                    if(!keys.TryGetValue(key,out var interned))throw new InvalidDataException("Unknown DMM tile key: "+key);
                    int at=(block.Y-1+y)*width+block.X-1+x;
                    if(grid[at] is not null)throw new InvalidDataException("Overlapping DMM blocks.");
                    grid[at]=interned;
                }
        }
        return new(defs,grid,width,height);
    }

    // dmm-tools only accepts rectangular maps with a key at each position.
    // Give it a dense copy of the requested layer, retaining the original atom expressions.
    internal static (int Width, int Height) WriteDenseLayer(string path, string destination, int layer, CancellationToken ct)
    {
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = Parse(File.ReadAllText(path), layer, ct, definitions);
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        int keyLength = definitions.Keys.First().Length;
        var positions = new int[keyLength];
        string prefix = "";
        string empty;
        while (true)
        {
            empty = new string(Array.ConvertAll(positions, position => alphabet[position]));
            if (!definitions.ContainsKey(empty)) break;
            int digit = positions.Length - 1;
            while (digit >= 0 && ++positions[digit] == alphabet.Length)
            {
                positions[digit--] = 0;
            }
            if (digit >= 0) continue;

            prefix = "a";
            empty = new string('b', keyLength + 1);
            break;
        }

        using var writer = new StreamWriter(destination);
        foreach (var (key, body) in definitions)
            writer.WriteLine($"\"{prefix}{key}\" = ({body})");

        writer.WriteLine($"\"{empty}\" = (/turf{{icon = null}},/area)");
        writer.WriteLine("(1,1,1) = {\"");
        for (int row = 0; row < index.Height; row++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = 0; x < index.Width; x++)
            {
                if (index.grid[row * index.Width + x] is { } key)
                {
                    writer.Write(prefix);
                    writer.Write(key);
                }
                else
                {
                    writer.Write(empty);
                }
            }
            writer.WriteLine();
        }
        writer.WriteLine("\"}");
        return (index.Width, index.Height);
    }

    private static IEnumerable<string> SplitAtoms(string value)
    {
        int start=0,depth=0;char quote='\0';bool escape=false;
        for(int i=0;i<value.Length;i++)
        {
            char c=value[i];
            if(quote!='\0'){
                if(escape){escape=false;continue;}
                if(c=='\\'){escape=true;continue;}
                if(c==quote)quote='\0';
                continue;
            }
            if(c is '"' or '\''){quote=c;continue;}
            if(c is '{' or '(' or '[')depth++;
            else if(c is '}' or ')' or ']')depth--;
            else if(c==','&&depth==0){yield return value[start..i];start=i+1;}
        }
        yield return value[start..];
    }
    private sealed class Cursor(string source)
    {
        public int Position {get;private set;}
        public char Peek=>Position<source.Length?source[Position]:'\0';
        public bool Skip()
        {
            while(Position<source.Length){
                if(char.IsWhiteSpace(Peek)||Peek=='\uFEFF'){Position++;continue;}
                if(source.AsSpan(Position).StartsWith("//")){while(Position<source.Length&&Peek!='\n')Position++;continue;}
                if(source.AsSpan(Position).StartsWith("/*")){int end=source.IndexOf("*/",Position+2,StringComparison.Ordinal);if(end<0)throw new InvalidDataException("Unclosed DMM comment.");Position=end+2;continue;}
                return true;
            }
            return false;
        }
        public void Expect(char c){Skip();if(Peek!=c)throw new InvalidDataException($"Expected {c} at {Position}.");Position++;}
        public string Quoted(char q)
        {
            Expect(q);int start=Position;
            while(Position<source.Length){
                char c=source[Position++];
                if(c=='\\'&&Position<source.Length){Position++;continue;}
                if(c==q)return source[start..(Position-1)];
            }
            throw new InvalidDataException("Unclosed DMM string.");
        }
        public string Group(char open,char close)
        {
            Expect(open);int start=Position,depth=1;
            while(Position<source.Length){
                char c=Peek;
                if(c is '"' or '\''){Quoted(c);continue;}
                Position++;
                if(c==open)depth++;
                else if(c==close&&--depth==0)return source[start..(Position-1)];
            }
            throw new InvalidDataException("Unclosed DMM group.");
        }
    }
}
