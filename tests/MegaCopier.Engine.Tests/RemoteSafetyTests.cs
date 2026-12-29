using System.Security.Cryptography;
using System.Text;
using MegaCopier.Engine.Remote;

namespace MegaCopier.Engine.Tests;

/// <summary>
/// Con móviles, servidores y nubes tampoco se puede perder nada: solo se borra lo que está comprobado en el otro lado, y
/// lo que había en el destino sigue ahí mientras lo nuevo no esté completo.
/// </summary>
public sealed class RemoteSafetyTests : IDisposable
{
    private const string PhoneId = @"\\?\usb#vid_18d1&pid_4ee1#abc#{6ac27878-a6fa-4155-ba85-f98f491d4f33}";
    private static readonly DateTime Date = new(2025, 6, 1, 10, 0, 0, DateTimeKind.Utc);
    private readonly TempDir _temp = new();
    private readonly FakePhone _phone = new();

    public RemoteSafetyTests()
    {
        Connections.FolderOverride = _temp.Combine("datos");
        Connections.SecretsOverride = [];
    }

    public void Dispose()
    {
        Connections.FolderOverride = null;
        Connections.SecretsOverride = null;
        _temp.Dispose();
    }

    private static string Phone(string inner) => RemotePath.Format(PhoneId, "Pixel 8", "Almacenamiento interno/" + inner);

    private string Folder(string name) => Directory.CreateDirectory(_temp.Combine(name)).FullName;

    private CopyEngine Engine(CopyOptions options, Func<IRemoteStore>? open = null)
    {
        options.ProgressInterval = TimeSpan.Zero;
        return new CopyEngine(options) { RemoteOpener = _ => open is null ? _phone : open() };
    }

    private string PcFile(string name, string text)
    {
        string path = Path.Combine(Folder("pc"), name);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, Date);
        return path;
    }

    [Fact]
    public void Al_mover_al_movil_no_se_borra_el_original_si_lo_que_hay_alli_es_otra_cosa()
    {
        _phone.File("Almacenamiento interno/Docs/datos.bin", "AAAA");
        string source = PcFile("datos.bin", "BBBB"); // mismo nombre y tamaño, otro contenido

        var result = Engine(new CopyOptions { Move = true }).Run(new CopyJobRequest([source], Phone("Docs")));

        Assert.Equal("BBBB", File.ReadAllText(source));
        Assert.Equal("AAAA", _phone.Text("Almacenamiento interno/Docs/datos.bin"));
        Assert.Single(result.Failures);
        Assert.Equal(0, result.FilesSkipped);
    }

    [Fact]
    public void Al_mover_del_movil_no_se_borra_el_original_si_lo_del_PC_es_otra_cosa()
    {
        _phone.File("Almacenamiento interno/DCIM/datos.bin", "AAAA", Date);
        PcFile("datos.bin", "BBBB");

        var result = Engine(new CopyOptions { Move = true }).Run(new CopyJobRequest([Phone("DCIM/datos.bin")], Folder("pc")));

        Assert.Equal("AAAA", _phone.Text("Almacenamiento interno/DCIM/datos.bin"));
        Assert.Equal("BBBB", File.ReadAllText(_temp.Combine("pc", "datos.bin")));
        Assert.Single(result.Failures);
    }

    [Fact]
    public void Al_mover_una_carpeta_con_filtro_lo_que_no_se_copia_sigue_en_el_movil()
    {
        _phone.File("Almacenamiento interno/DCIM/a.jpg", "foto");
        _phone.File("Almacenamiento interno/DCIM/b.mp4", "vídeo");
        _phone.File("Almacenamiento interno/DCIM/sub/c.mp4", "otro vídeo");
        _phone.File("Almacenamiento interno/DCIM/fotos/d.jpg", "otra foto");
        var options = new CopyOptions { Move = true };
        options.Filter.Include.Add("*.jpg");

        var result = Engine(options).Run(new CopyJobRequest([Phone("DCIM")], Folder("pc")));

        Assert.Empty(result.Failures);
        Assert.Equal(2, result.FilesCopied);
        Assert.Null(_phone.Text("Almacenamiento interno/DCIM/a.jpg"));
        Assert.Equal("vídeo", _phone.Text("Almacenamiento interno/DCIM/b.mp4"));
        Assert.Equal("otro vídeo", _phone.Text("Almacenamiento interno/DCIM/sub/c.mp4"));
        Assert.DoesNotContain(_phone.Objects.Values, o => o.Name == "fotos"); // la que quedó vacía sí se quita
    }

    [Fact]
    public void Una_foto_hecha_mientras_se_mueve_la_carpeta_no_se_borra()
    {
        string first = _phone.File("Almacenamiento interno/DCIM/a.jpg", "foto");
        _phone.Corrupt = (id, data) =>
        {
            if (id == first && _phone.Text("Almacenamiento interno/DCIM/nueva.jpg") is null)
            {
                _phone.File("Almacenamiento interno/DCIM/nueva.jpg", "recién hecha");
            }

            return data;
        };

        Engine(new CopyOptions { Move = true }).Run(new CopyJobRequest([Phone("DCIM")], Folder("pc")));

        Assert.Equal("foto", File.ReadAllText(_temp.Combine("pc", "DCIM", "a.jpg")));
        Assert.Equal("recién hecha", _phone.Text("Almacenamiento interno/DCIM/nueva.jpg"));
    }

    [Fact]
    public void Si_la_copia_del_movil_no_coincide_el_archivo_anterior_del_PC_sigue_ahi()
    {
        _phone.File("Almacenamiento interno/x.txt", "versión nueva", Date.AddDays(1));
        string existing = PcFile("x.txt", "anterior");
        int reads = 0;
        _phone.Corrupt = (_, data) => ++reads == 1 ? Encoding.UTF8.GetBytes("versión nuevA") : data; // el cable falla al copiar

        var result = Engine(new CopyOptions { Conflict = ConflictPolicy.Overwrite, Verify = true, VerifySource = true })
            .Run(new CopyJobRequest([Phone("x.txt")], Folder("pc")));

        Assert.Single(result.Failures);
        Assert.Equal("anterior", File.ReadAllText(existing));
        Assert.Empty(Directory.GetFiles(_temp.Combine("pc"), "*.mcpart"));
    }

    [Theory]
    [InlineData("ftp")]
    [InlineData("s3")]
    public void Un_servidor_que_corta_a_mitad_no_deja_un_archivo_incompleto_ni_pierde_el_original(string kind)
    {
        byte[] data = RandomNumberGenerator.GetBytes(400_000);
        string pc = Folder("pc");
        Connection connection;
        IDisposable server;
        Func<byte[]?> onServer;
        if (kind == "ftp")
        {
            string root = Folder("servidor");
            File.WriteAllBytes(Path.Combine(root, "a.bin"), data);
            var ftp = new FakeFtp(root, "ana", "secreta") { CutDownloadsAt = 150_000 };
            (server, onServer) = (ftp, () => File.Exists(Path.Combine(root, "a.bin")) ? File.ReadAllBytes(Path.Combine(root, "a.bin")) : null);
            connection = new Connection { Name = "NAS", Kind = ConnectionKind.Ftp, Host = "127.0.0.1", Port = ftp.Port, User = "ana" };
        }
        else
        {
            var s3 = new FakeS3("secreta") { CutDownloadsAt = 150_000 };
            s3.Objects["mega/a.bin"] = data;
            (server, onServer) = (s3, () => s3.Objects.GetValueOrDefault("mega/a.bin"));
            connection = new Connection { Name = "Cubo", Kind = ConnectionKind.S3, Host = s3.Endpoint, User = "AKID", Root = "cubo/mega", Region = "eu-west-1" };
        }

        using (server)
        {
            var result = Engine(new CopyOptions { Move = true }, () => Connections.Open(connection, "secreta"))
                .Run(new CopyJobRequest([RemotePath.Format(connection.Id, connection.Name, "a.bin")], pc));

            Assert.Single(result.Failures);
            Assert.Equal(0, result.FilesCopied);
            Assert.Empty(Directory.GetFiles(pc));
            Assert.Equal(data, onServer());
        }
    }

    [Fact]
    public void Si_el_servidor_rechaza_la_subida_sigue_el_archivo_que_tenia()
    {
        using var server = new FakeS3("secreta");
        server.Objects["mega/a.txt"] = "anterior, más largo"u8.ToArray();
        var connection = new Connection { Name = "Cubo", Kind = ConnectionKind.S3, Host = server.Endpoint, User = "AKID", Root = "cubo/mega", Region = "eu-west-1" };
        string source = PcFile("a.txt", "nuevo");
        CopyEngine Engine2() => Engine(new CopyOptions { Move = true, Conflict = ConflictPolicy.Overwrite }, () => Connections.Open(connection, "secreta"));
        var request = new CopyJobRequest([source], RemotePath.Format(connection.Id, connection.Name, ""));

        server.RejectUploads = true;
        Assert.Single(Engine2().Run(request).Failures);
        Assert.Equal("anterior, más largo", Encoding.UTF8.GetString(server.Objects["mega/a.txt"]));
        Assert.Equal("nuevo", File.ReadAllText(source));

        server.RejectUploads = false;
        Assert.Empty(Engine2().Run(request).Failures);
        Assert.Equal("nuevo", Encoding.UTF8.GetString(server.Objects["mega/a.txt"]));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void En_Google_Drive_reemplazar_deja_un_solo_archivo_y_mover_conserva_los_documentos_de_Google()
    {
        using var fake = new FakeGoogleDrive();
        var connection = fake.Connection();
        using var browser = new HttpClient();
        string refresh = CloudAuth.SignInAsync(connection, url => _ = browser.GetAsync(url)).GetAwaiter().GetResult();
        string folder;
        using (var store = Connections.Open(connection, refresh))
        {
            folder = store.CreateFolder(store.RootId, "Trabajo");
            store.Upload(folder, "a.txt", new MemoryStream("anterior"u8.ToArray()), 8, CancellationToken.None);
        }

        fake.Nodes["doc-x"] = new CloudNode { Id = "doc-x", Name = "Presupuesto#gdoc", ParentId = folder };
        string remote = RemotePath.Format(connection.Id, connection.Name, "Trabajo");
        var replace = Engine(new CopyOptions { Conflict = ConflictPolicy.Overwrite }, () => Connections.Open(connection, refresh))
            .Run(new CopyJobRequest([PcFile("a.txt", "nuevo")], remote));
        Assert.Empty(replace.Failures);
        var file = Assert.Single(fake.Nodes.Values, n => n.Name == "a.txt" && !n.Trashed);
        Assert.Equal("nuevo", Encoding.UTF8.GetString(file.Data));

        var move = Engine(new CopyOptions { Move = true }, () => Connections.Open(connection, refresh)).Run(new CopyJobRequest([remote], Folder("vuelta")));
        Assert.Empty(move.Failures);
        Assert.Equal("nuevo", File.ReadAllText(_temp.Combine("vuelta", "Trabajo", "a.txt")));
        Assert.False(fake.Nodes["doc-x"].Trashed);
        Assert.False(fake.Nodes[folder].Trashed); // su carpeta tampoco: dentro sigue el documento
        Assert.True(file.Trashed);
    }
}
