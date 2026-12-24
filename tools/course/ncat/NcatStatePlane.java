import gov.noaa.ngs.transform.CoordinateTransformation;
import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;
import java.util.Locale;

/** Offline NOAA NCAT projection for the NAD83(2011), Arizona West route. */
public class NcatStatePlane {
    public static void main(String[] args) throws Exception {
        Locale.setDefault(Locale.US);
        CoordinateTransformation projection = CoordinateTransformation.getInstance("0203", "nad83");
        try (BufferedReader input = new BufferedReader(
                new InputStreamReader(System.in, StandardCharsets.UTF_8))) {
            String line;
            while ((line = input.readLine()) != null) {
                String[] point = line.trim().split("\\s+");
                if (point.length != 2) throw new IllegalArgumentException("Expected longitude latitude.");
                double longitude = Double.parseDouble(point[0]);
                double latitude = Double.parseDouble(point[1]);
                if (!Double.isFinite(longitude) || longitude < -180 || longitude > 180
                        || !Double.isFinite(latitude) || latitude < -90 || latitude > 90) {
                    throw new IllegalArgumentException("Invalid geographic coordinate.");
                }
                String[] fields = projection.toProjectedCoordinates(latitude, longitude).split(",");
                if (fields.length != 7 || !fields[1].equals("0203")) {
                    throw new IllegalStateException("Unexpected NOAA NCAT result.");
                }
                // NOAA emits northing first. The worker protocol is easting then northing in metres.
                System.out.println(fields[4] + "\t" + fields[3]);
            }
        }
    }
}
